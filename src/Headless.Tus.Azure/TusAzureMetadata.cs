// Copyright (c) Mahmoud Shaheen. All rights reserved.

using tusdotnet.Models;
using tusdotnet.Parsers;

namespace Headless.Tus.Models;

internal sealed class TusAzureMetadata
{
    public const string UploadLengthKey = "tus_upload_length";
    public const string ExpirationKey = "tus_expiration";
    public const string FinishedExpirationKey = "tus_finished_expiration";
    public const string ClaimTokenKey = "tus_claim_token";
    public const string ClaimExpirationKey = "tus_claim_expiration";
    public const string CreatedDateKey = "tus_created";
    public const string ConcatTypeKey = "tus_concat_type";
    public const string PartialUploadsKey = "tus_partial_uploads";
    public const string DeletePartialsKey = "tus_delete_partials";
    public const string LastChunkBlocksKey = "tus_last_chunk_blocks";
    public const string LastChunkChecksumKey = "tus_last_chunk_checksum";
    public const string LastChunkOffsetKey = "tus_last_chunk_offset";
    public const string VerifiedOffsetKey = "tus_verified_offset";

    /// <summary>
    /// Blob-metadata key holding the client's Upload-Metadata header value <em>verbatim</em>.
    /// </summary>
    /// <remarks>
    /// The TUS spec requires HEAD responses to echo Upload-Metadata "as specified by the Client",
    /// so the raw string is stored untouched in a single value instead of being exploded into
    /// per-key blob metadata: Azure metadata keys cannot represent arbitrary TUS keys (case,
    /// dashes, unicode) and Azure metadata values must be ASCII, while the raw TUS string —
    /// ASCII keys plus base64 values — always is. The decoded per-key view is derived on demand
    /// via <see cref="ToUser"/> / <see cref="ToTus"/>.
    /// </remarks>
    public const string RawMetadataKey = "tus_metadata";

    // Azure caps a blob's total metadata (all keys + values) at 8 KB. Leave headroom for the
    // store's own tus_* tracking keys and reject oversized Upload-Metadata with an actionable
    // message instead of an opaque Azure 400 at blob creation.
    private const int _MaxRawMetadataLength = 7 * 1024;

    // Azure's hard cap on the total size of all blob-metadata names + values.
    private const int _MaxTotalMetadataLength = 8 * 1024;

    // The keys a finished upload gains later, each with its longest value: an instant in round-trip format has 33
    // characters, a token 32.
    private static readonly (string Key, int ValueLength)[] _LateKeys =
    [
        (ExpirationKey, 33),
        (FinishedExpirationKey, 33),
        (ClaimExpirationKey, 33),
        (ClaimTokenKey, 32),
    ];

    private TusAzureMetadata(IDictionary<string, string> decodedMetadata)
    {
        _decodedMetadata = decodedMetadata;
    }

    private readonly IDictionary<string, string> _decodedMetadata;

    public DateTimeOffset? CreatedAt
    {
        get
        {
            return
                _decodedMetadata.TryGetValue(CreatedDateKey, out var value) && _ParseDateTimeOffset(value, out var date)
                ? date
                : null;
        }
        set
        {
            if (value.HasValue)
            {
                _decodedMetadata[CreatedDateKey] = value.Value.ToString("O");
            }
            else
            {
                _decodedMetadata.Remove(CreatedDateKey);
            }
        }
    }

    public DateTimeOffset? ExpiresAt
    {
        get =>
            _decodedMetadata.TryGetValue(ExpirationKey, out var value) && _ParseDateTimeOffset(value, out var date)
                ? date
                : null;
        set
        {
            if (value.HasValue)
            {
                _decodedMetadata[ExpirationKey] = value.Value.ToString("O");
            }
            else
            {
                _decodedMetadata.Remove(ExpirationKey);
            }
        }
    }

    /// <summary>
    /// The instant after which the cleanup removes the upload once it is finished. Kept apart from
    /// <see cref="ExpiresAt"/>, which tusdotnet keeps writing and which never removes a finished upload.
    /// </summary>
    public DateTimeOffset? FinishedExpiresAt
    {
        get =>
            _decodedMetadata.TryGetValue(FinishedExpirationKey, out var value)
            && _ParseDateTimeOffset(value, out var date)
                ? date
                : null;
        set
        {
            if (value.HasValue)
            {
                _decodedMetadata[FinishedExpirationKey] = value.Value.ToString("O");
            }
            else
            {
                _decodedMetadata.Remove(FinishedExpirationKey);
            }
        }
    }

    /// <summary>
    /// The consumer that holds the finished upload, or <see langword="null"/> when none does. It outlasts
    /// <see cref="ClaimExpiresAt"/> until another consumer or the cleanup takes the upload.
    /// </summary>
    public Guid? ClaimToken
    {
        get =>
            _decodedMetadata.TryGetValue(ClaimTokenKey, out var value) && Guid.TryParseExact(value, "N", out var token)
                ? token
                : null;
        set
        {
            if (value.HasValue)
            {
                _decodedMetadata[ClaimTokenKey] = value.Value.ToString("N");
            }
            else
            {
                _decodedMetadata.Remove(ClaimTokenKey);
            }
        }
    }

    /// <summary>When another consumer or the cleanup may take the upload from the one that holds it.</summary>
    public DateTimeOffset? ClaimExpiresAt
    {
        get =>
            _decodedMetadata.TryGetValue(ClaimExpirationKey, out var value) && _ParseDateTimeOffset(value, out var date)
                ? date
                : null;
        set
        {
            if (value.HasValue)
            {
                _decodedMetadata[ClaimExpirationKey] = value.Value.ToString("O");
            }
            else
            {
                _decodedMetadata.Remove(ClaimExpirationKey);
            }
        }
    }

    /// <summary>Whether a consumer's claim keeps every other consumer and the cleanup away from the upload.</summary>
    public bool IsClaimed(DateTimeOffset now)
    {
        return ClaimToken is not null && ClaimExpiresAt > now;
    }

    public long? UploadLength
    {
        // Missing/unparseable returns null (unknown length) rather than 0; the Creation-Defer-Length flow relies on
        // "unknown" being distinct from a zero-byte upload, and 0 would otherwise trip the upload-length guard.
        // Negative values (tusdotnet's -1 defer-length sentinel) also map to null so a stray persisted -1 can
        // never resurface as a real length in HEAD responses or the too-much-data guard.
        get =>
            _decodedMetadata.TryGetValue(UploadLengthKey, out var value)
            && long.TryParse(value, CultureInfo.InvariantCulture, out var length)
            && length >= 0
                ? length
                : null;
        set
        {
            if (value.HasValue)
            {
                _decodedMetadata[UploadLengthKey] = value.Value.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                _decodedMetadata.Remove(UploadLengthKey);
            }
        }
    }

    /// <summary>
    /// The staged-but-uncommitted block range of the most recent checksum-header append, or
    /// <see langword="null"/> when nothing is staged. Stored as a constant-size
    /// <c>token:firstIndex:count</c> value (see <see cref="TusStagedBlocks"/>) so the tracking can
    /// never exceed Azure's 8&#160;KB blob-metadata cap regardless of how many blocks one PATCH stages.
    /// </summary>
    public TusStagedBlocks? LastChunkBlocks
    {
        get => _decodedMetadata.TryGetValue(LastChunkBlocksKey, out var value) ? TusStagedBlocks.Parse(value) : null;
        set
        {
            if (value is { Count: > 0 } staged)
            {
                _decodedMetadata[LastChunkBlocksKey] = staged.ToMetadataValue();
            }
            else
            {
                _decodedMetadata.Remove(LastChunkBlocksKey);
            }
        }
    }

    public string? LastChunkChecksum
    {
        get => _decodedMetadata.TryGetValue(LastChunkChecksumKey, out var value) ? value : null;
        set
        {
            if (string.IsNullOrEmpty(value))
            {
                _decodedMetadata.Remove(LastChunkChecksumKey);
            }
            else
            {
                _decodedMetadata[LastChunkChecksumKey] = value;
            }
        }
    }

    /// <summary>
    /// The committed offset immediately <em>before</em> the most recent append — the rollback
    /// point for discarding that chunk when a checksum-trailer verification fails.
    /// </summary>
    public long? LastChunkOffset
    {
        get =>
            _decodedMetadata.TryGetValue(LastChunkOffsetKey, out var value)
            && long.TryParse(value, CultureInfo.InvariantCulture, out var offset)
            && offset >= 0
                ? offset
                : null;
        set
        {
            if (value.HasValue)
            {
                _decodedMetadata[LastChunkOffsetKey] = value.Value.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                _decodedMetadata.Remove(LastChunkOffsetKey);
            }
        }
    }

    /// <summary>
    /// The offset up to which the upload's bytes are verified, set only while a checksum-trailer chunk is committed
    /// but not yet verified; <see langword="null"/> means every committed byte counts. Offset reads report this value
    /// instead of the committed length, so a verification that fails or never runs leaves the upload resumable from
    /// before the chunk instead of reporting unverified bytes as uploaded.
    /// </summary>
    public long? VerifiedOffset
    {
        get =>
            _decodedMetadata.TryGetValue(VerifiedOffsetKey, out var value)
            && long.TryParse(value, CultureInfo.InvariantCulture, out var offset)
            && offset >= 0
                ? offset
                : null;
        set
        {
            if (value.HasValue)
            {
                _decodedMetadata[VerifiedOffsetKey] = value.Value.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                _decodedMetadata.Remove(VerifiedOffsetKey);
            }
        }
    }

    /// <summary>
    /// The offset a client may resume from: the committed length, capped by <see cref="VerifiedOffset"/> while a
    /// checksum-trailer chunk waits for verification.
    /// </summary>
    public long GetVerifiedLength(long committedLength)
    {
        return VerifiedOffset is { } verified && verified < committedLength ? verified : committedLength;
    }

    public string? ConcatType
    {
        get => _decodedMetadata.TryGetValue(ConcatTypeKey, out var value) ? value : null;
        set
        {
            if (string.IsNullOrEmpty(value))
            {
                _decodedMetadata.Remove(ConcatTypeKey);
            }
            else
            {
                _decodedMetadata[ConcatTypeKey] = value;
            }
        }
    }

    public string[]? PartialUploads
    {
        get =>
            _decodedMetadata.TryGetValue(PartialUploadsKey, out var value)
                ? value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : null;
        set
        {
            if (value == null || value.Length == 0)
            {
                _decodedMetadata.Remove(PartialUploadsKey);
            }
            else
            {
                _decodedMetadata[PartialUploadsKey] = string.Join(',', value);
            }
        }
    }

    /// <summary>
    /// Whether the <see cref="PartialUploads"/> of this final upload still have to be deleted. Written with the final
    /// blob and cleared once they are gone, so a process that stops in between leaves the mark for a cleanup pass.
    /// </summary>
    public bool DeletesPartials
    {
        get => _decodedMetadata.ContainsKey(DeletePartialsKey);
        set
        {
            if (value)
            {
                _decodedMetadata[DeletePartialsKey] = "1";
            }
            else
            {
                _decodedMetadata.Remove(DeletePartialsKey);
            }
        }
    }

    /// <summary>The client's Upload-Metadata header value verbatim, or <see langword="null"/> when none was supplied.</summary>
    public string? RawMetadata
    {
        get => _decodedMetadata.TryGetValue(RawMetadataKey, out var value) ? value : null;
        set
        {
            if (string.IsNullOrEmpty(value))
            {
                _decodedMetadata.Remove(RawMetadataKey);
            }
            else
            {
                _decodedMetadata[RawMetadataKey] = value;
            }
        }
    }

    /// <summary>
    /// Asserts the composed blob metadata (all keys + values) fits Azure's 8&#160;KB cap with room for the expiration,
    /// the removal deadline, and the claim a finished upload can still be given, throwing an actionable
    /// <see cref="TusStoreException"/> instead of letting the commit fail with an opaque Azure 400.
    /// </summary>
    /// <remarks>
    /// <see cref="FromTus"/> bounds the verbatim <c>Upload-Metadata</c> alone, but system <c>tus_*</c>
    /// keys are added afterwards — notably <see cref="PartialUploads"/> on a concat final, whose
    /// comma-joined id list is unbounded in count — so the composed total can exceed the cap even
    /// when each part passed its own guard. Keys and values are ASCII (raw metadata is ASCII-validated
    /// in <see cref="FromTus"/>; the <c>tus_*</c> keys and values are ASCII), so character count equals
    /// byte count.
    /// </remarks>
    public void EnsureWithinAzureMetadataLimit()
    {
        var total = 0L;

        foreach (var (key, value) in _decodedMetadata)
        {
            total += key.Length + value.Length;
        }

        var limit = _MaxTotalMetadataLength;

        foreach (var (key, valueLength) in _LateKeys)
        {
            if (!_decodedMetadata.ContainsKey(key))
            {
                limit -= key.Length + valueLength;
            }
        }

        if (total > limit)
        {
            throw new TusStoreException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Blob metadata is too large ({total} bytes). Azure Blob Storage caps blob metadata (all keys and values) at {_MaxTotalMetadataLength} bytes, and {_MaxTotalMetadataLength - limit} of them are kept for the upload's expiration, its removal deadline, and its consumer's claim. Reduce Upload-Metadata or the number of partial uploads in the concatenation."
                )
            );
        }
    }

    #region From/To Converters

    public IDictionary<string, string> ToAzure()
    {
        return _decodedMetadata;
    }

    public static TusAzureMetadata FromAzure(IDictionary<string, string> metadata)
    {
        return new(metadata);
    }

    /// <summary>
    /// Returns the user-supplied metadata as decoded key/value pairs (UTF-8), with the client's
    /// original keys preserved. System <c>tus_*</c> keys are never part of the result.
    /// </summary>
    /// <exception cref="TusStoreException">thrown if the stored metadata string is corrupted</exception>
    public Dictionary<string, string> ToUser()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (key, value) in ToTus())
        {
            result[key] = value.GetString(Encoding.UTF8);
        }

        return result;
    }

    /// <summary>
    /// Returns the client's Upload-Metadata header value verbatim, or <see cref="string.Empty"/>
    /// when the client supplied none — the round-trip contract for HEAD responses.
    /// </summary>
    public string ToTusString()
    {
        return RawMetadata ?? string.Empty;
    }

    /// <summary>
    /// Returns the user-supplied metadata as tusdotnet <see cref="Metadata"/> values keyed by the
    /// client's original keys.
    /// </summary>
    /// <exception cref="TusStoreException">thrown if the stored metadata string is corrupted</exception>
    public Dictionary<string, Metadata> ToTus()
    {
        var parseResult = MetadataParser.ParseAndValidate(MetadataParsingStrategy.AllowEmptyValues, ToTusString());

        // The raw string was validated when the upload was created, so a parse failure here means
        // the blob metadata was corrupted out-of-band; fail loudly rather than silently dropping it.
        return parseResult.Success
            ? parseResult.Metadata
            : throw new TusStoreException($"Stored TUS metadata is corrupted: {parseResult.ErrorMessage}");
    }

    public static TusAzureMetadata FromTus(string? metadata)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        if (string.IsNullOrEmpty(metadata))
        {
            return new(result);
        }

        var parseResult = MetadataParser.ParseAndValidate(MetadataParsingStrategy.AllowEmptyValues, metadata);

        if (!parseResult.Success)
        {
            throw new TusStoreException(parseResult.ErrorMessage);
        }

        // The raw string is persisted as a single Azure metadata value, which must be ASCII with no
        // control characters. A spec-conforming Upload-Metadata header (ASCII keys + base64 values)
        // always satisfies this; anything else would otherwise surface as an opaque Azure 400.
        foreach (var c in metadata)
        {
            if (c > 127 || char.IsControl(c))
            {
                throw new TusStoreException("Upload-Metadata must contain only printable ASCII characters.");
            }
        }

        if (metadata.Length > _MaxRawMetadataLength)
        {
            throw new TusStoreException(
                $"Upload-Metadata is too large ({metadata.Length} characters). "
                    + $"Azure Blob Storage caps blob metadata at 8 KB; at most {_MaxRawMetadataLength} characters are supported."
            );
        }

        result[RawMetadataKey] = metadata;

        return new(result);
    }

    #endregion

    #region Helpers

    private static bool _ParseDateTimeOffset(string value, out DateTimeOffset date)
    {
        return DateTimeOffset.TryParseExact(
            value,
            "o",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out date
        );
    }

    #endregion
}
