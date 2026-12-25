// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.Tus.Models;
using tusdotnet.Models;

namespace Tests.Azure;

public sealed class TusAzureMetadataTests : TestBase
{
    #region FromTus - Parsing

    [Fact]
    public void should_store_raw_metadata_verbatim()
    {
        // given - base64 encoded values: "test.txt" -> "dGVzdC50eHQ=", "value1" -> "dmFsdWUx"
        const string tusString = "filename dGVzdC50eHQ=,custom dmFsdWUx";

        // when
        var metadata = TusAzureMetadata.FromTus(tusString);

        // then - the raw string is stored untouched in a single metadata entry
        var azure = metadata.ToAzure();
        azure.Should().ContainSingle();
        azure.Should().ContainKey(TusAzureMetadata.RawMetadataKey).WhoseValue.Should().Be(tusString);
    }

    [Fact]
    public void should_decode_base64_values_via_to_user()
    {
        // given - "Hello World!" base64 = "SGVsbG8gV29ybGQh"
        const string tusString = "message SGVsbG8gV29ybGQh";

        // when
        var metadata = TusAzureMetadata.FromTus(tusString);

        // then
        metadata.ToUser().Should().ContainKey("message").WhoseValue.Should().Be("Hello World!");
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void should_handle_null_or_empty_metadata_string(string? tusString)
    {
        // when
        var metadata = TusAzureMetadata.FromTus(tusString);

        // then
        metadata.ToAzure().Should().BeEmpty();
        metadata.ToUser().Should().BeEmpty();
    }

    [Theory]
    [InlineData("FileName dGVzdC50eHQ=", "FileName")]
    [InlineData("key-with-dashes dmFsdWU=", "key-with-dashes")]
    [InlineData("123key dmFsdWU=", "123key")]
    public void should_preserve_key_format_verbatim(string tusString, string expectedKey)
    {
        // given - TUS keys are case-sensitive, may contain dashes or leading digits, and must round-trip untouched
        // when
        var metadata = TusAzureMetadata.FromTus(tusString);

        // then
        metadata.ToTusString().Should().Be(tusString);
        metadata.ToUser().Should().ContainKey(expectedKey);
    }

    [Fact]
    public void should_support_non_ascii_metadata_values()
    {
        // given - an Arabic filename; the VALUE bytes are arbitrary UTF-8, but the raw TUS string
        // itself stays ASCII (base64), so it is storable as an Azure metadata value
        const string arabicFileName = "ملف.pdf";
        var tusString = $"filename {arabicFileName.ToBase64()}";

        // when
        var metadata = TusAzureMetadata.FromTus(tusString);

        // then
        metadata.ToTusString().Should().Be(tusString);
        metadata.ToUser().Should().ContainKey("filename").WhoseValue.Should().Be(arabicFileName);
    }

    [Fact]
    public void should_allow_user_keys_matching_system_key_names()
    {
        // given - a user key that matches a reserved tus_* blob-metadata key; user metadata lives
        // inside a single raw value now, so it can never overwrite the store's tracking keys
        var tusString = $"{TusAzureMetadata.ExpirationKey} dmFsdWU=";

        // when
        var metadata = TusAzureMetadata.FromTus(tusString);

        // then
        metadata.ExpiresAt.Should().BeNull(); // system state untouched
        metadata.ToTusString().Should().Be(tusString);
        metadata.ToUser().Should().ContainKey(TusAzureMetadata.ExpirationKey);
    }

    [Fact]
    public void should_handle_valueless_keys()
    {
        // given - the TUS spec allows keys without a value ("is_confidential")
        const string tusString = "is_confidential";

        // when
        var metadata = TusAzureMetadata.FromTus(tusString);

        // then
        metadata.ToTusString().Should().Be(tusString);
        metadata.ToUser().Should().ContainKey("is_confidential").WhoseValue.Should().BeEmpty();
    }

    [Fact]
    public void should_reject_invalid_metadata_string()
    {
        // given - a value that is not valid base64
        const string tusString = "filename not!!base64";

        // when
        var act = () => TusAzureMetadata.FromTus(tusString);

        // then
        act.Should().Throw<TusStoreException>();
    }

    #endregion

    #region FromTus Guard Rails

    [Theory]
    [InlineData("filename w6ZibGVy,café dmFsdWU=")]
    [InlineData("filename\tdmFsdWU=")]
    public void should_reject_metadata_with_non_printable_ascii_characters(string metadata)
    {
        // given - the raw Upload-Metadata string is persisted as a single Azure metadata value,
        // which must be printable ASCII; tusdotnet's parser only validates structure and base64 values,
        // so non-ASCII keys or control characters must be stopped by the store's own guard.
        var act = () => TusAzureMetadata.FromTus(metadata);

        // then
        act.Should().Throw<TusStoreException>().WithMessage("*printable ASCII*");
    }

    [Fact]
    public void should_keep_room_for_what_a_finished_upload_gains_later()
    {
        // given - a final upload whose partial ids fill the metadata as far as the store accepts
        const int azureLimit = 8 * 1024;
        const int keptBytes = 203;
        var metadata = TusAzureMetadata.FromTus(null);
        metadata.PartialUploads = [new string('a', azureLimit - keptBytes - TusAzureMetadata.PartialUploadsKey.Length)];
        var accept = metadata.EnsureWithinAzureMetadataLimit;
        accept.Should().NotThrow();

        // when - it gets its expiration, its deadline, and a consumer's claim
        var instant = new DateTimeOffset(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        metadata.ExpiresAt = instant;
        metadata.FinishedExpiresAt = instant;
        metadata.ClaimExpiresAt = instant;
        metadata.ClaimToken = Guid.NewGuid();

        // then - Azure still accepts it, and not one byte more was taken from the client
        metadata.ToAzure().Sum(static pair => pair.Key.Length + pair.Value.Length).Should().Be(azureLimit);
        accept.Should().NotThrow();
        metadata.PartialUploads = [metadata.PartialUploads![0] + "a"];
        accept.Should().Throw<TusStoreException>().WithMessage("*too large*");
        metadata.ClaimToken = null;
        accept.Should().Throw<TusStoreException>().WithMessage("*too large*");
    }

    [Fact]
    public void should_round_trip_a_claim_and_leave_nothing_of_one_that_ended()
    {
        // given
        var now = new DateTimeOffset(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        var token = Guid.NewGuid();
        var metadata = TusAzureMetadata.FromTus("filename dGVzdC5iaW4=");
        metadata.ClaimToken = token;
        metadata.ClaimExpiresAt = now;

        // when
        var read = TusAzureMetadata.FromAzure(
            new Dictionary<string, string>(metadata.ToAzure(), StringComparer.Ordinal)
        );

        // then - it holds the upload until its expiry, and the client never sees it
        read.ClaimToken.Should().Be(token);
        read.ClaimExpiresAt.Should().Be(now);
        read.IsClaimed(now.AddTicks(-1)).Should().BeTrue();
        read.IsClaimed(now).Should().BeFalse();
        read.ToUser().Should().ContainSingle().Which.Key.Should().Be("filename");

        // and one that ended leaves the metadata an upload without a claim has
        read.ClaimToken = null;
        read.ClaimExpiresAt = null;
        read.ToAzure().Keys.Should().Equal(TusAzureMetadata.RawMetadataKey);
        read.IsClaimed(now.AddTicks(-1)).Should().BeFalse();
    }

    [Fact]
    public void should_reject_oversized_metadata()
    {
        // given - Azure caps total blob metadata at 8 KB; the store reserves headroom for its own
        // tus_* keys and rejects raw Upload-Metadata above ~7 KB with an actionable message
        var oversized = $"filename {Convert.ToBase64String("x"u8.ToArray())},k {new string('A', 7 * 1024)}";

        // when
        var act = () => TusAzureMetadata.FromTus(oversized);

        // then
        act.Should().Throw<TusStoreException>().WithMessage("*too large*");
    }

    [Fact]
    public void should_accept_metadata_at_the_size_limit()
    {
        // given - exactly 7 KB must round-trip (the guard is exclusive); the value length is a
        // multiple of 4 so it stays valid base64
        var value = new string('A', (7 * 1024) - "fnm ".Length);
        var metadata = $"fnm {value}";
        metadata.Should().HaveLength(7 * 1024);

        // when
        var result = TusAzureMetadata.FromTus(metadata);

        // then
        result.ToTusString().Should().Be(metadata);
    }

    #endregion

    #region Conversions and Round-Trip

    [Fact]
    public void should_convert_to_azure_dictionary()
    {
        // given
        var (dict, metadata) = _FromAzure(("filename", "test.txt"), ("custom", "value"));

        // when
        var azure = metadata.ToAzure();

        // then
        azure.Should().BeSameAs(dict);
        azure.Should().HaveCount(2);
        azure["filename"].Should().Be("test.txt");
        azure["custom"].Should().Be("value");
    }

    [Fact]
    public void should_convert_to_user_dictionary_excluding_system_keys()
    {
        // given - user metadata plus the store's own tracking keys on the same blob
        var (_, metadata) = _FromAzure(
            (TusAzureMetadata.RawMetadataKey, $"custom_key {"custom_value".ToBase64()},another {"data".ToBase64()}"),
            (TusAzureMetadata.UploadLengthKey, "12345"),
            (TusAzureMetadata.ExpirationKey, "2024-01-01T00:00:00Z"),
            (TusAzureMetadata.CreatedDateKey, "2024-01-01T00:00:00Z"),
            (TusAzureMetadata.ConcatTypeKey, "final"),
            (TusAzureMetadata.PartialUploadsKey, "id1,id2"),
            (TusAzureMetadata.LastChunkBlocksKey, "block1,block2"),
            (TusAzureMetadata.LastChunkChecksumKey, "abc123")
        );

        // when
        var user = metadata.ToUser();

        // then - only the pairs from the raw Upload-Metadata value are surfaced
        user.Should().HaveCount(2);
        user.Should().ContainKey("custom_key").WhoseValue.Should().Be("custom_value");
        user.Should().ContainKey("another").WhoseValue.Should().Be("data");
    }

    [Fact]
    public void should_return_empty_user_dictionary_when_only_system_keys()
    {
        // given
        var (_, metadata) = _FromAzure(
            (TusAzureMetadata.UploadLengthKey, "12345"),
            (TusAzureMetadata.CreatedDateKey, "2024-01-01T00:00:00Z")
        );

        // when / then
        metadata.ToUser().Should().BeEmpty();
    }

    [Theory]
    [InlineData("FileName dGVzdC50eHQ=,x-custom dmFsdWUx")]
    [InlineData("ZFileName dGVzdC50eHQ=,a-custom dmFsdWUx,is_confidential")]
    public void should_round_trip_raw_metadata_verbatim(string originalTusString)
    {
        // given - key order, casing, dashes, and separators must all survive the round-trip byte-for-byte
        // (HEAD must echo Upload-Metadata "as specified by the Client")
        var metadata = TusAzureMetadata.FromTus(originalTusString);

        // when / then
        metadata.ToTusString().Should().Be(originalTusString);
    }

    [Fact]
    public void should_exclude_system_keys_from_tus_string()
    {
        // given - system tracking keys live next to the raw value on the same blob
        var (_, metadata) = _FromAzure(
            (TusAzureMetadata.RawMetadataKey, "custom dmFsdWU="),
            (TusAzureMetadata.UploadLengthKey, "12345"),
            (TusAzureMetadata.CreatedDateKey, "2024-01-01T00:00:00Z")
        );

        // when / then
        metadata.ToTusString().Should().Be("custom dmFsdWU=");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_return_empty_tus_string_when_no_user_metadata(bool includeSystemKeys)
    {
        // given
        var (_, metadata) = includeSystemKeys ? _FromAzure((TusAzureMetadata.UploadLengthKey, "12345")) : _FromAzure();

        // when / then
        metadata.ToTusString().Should().BeEmpty();
    }

    [Fact]
    public void should_convert_to_tus_metadata_dictionary()
    {
        // given
        var metadata = TusAzureMetadata.FromTus($"filename {"test.txt".ToBase64()}");

        // when
        var tus = metadata.ToTus();

        // then
        tus.Should().ContainKey("filename");
        tus["filename"].GetString(Encoding.UTF8).Should().Be("test.txt");
    }

    [Fact]
    public void should_throw_when_stored_metadata_is_corrupted()
    {
        // given - blob metadata mutated out-of-band into something unparseable
        var (_, metadata) = _FromAzure((TusAzureMetadata.RawMetadataKey, "broken not!!base64"));

        // when
        var act = () => metadata.ToTus();

        // then - fail loudly instead of silently dropping the client's metadata
        act.Should().Throw<TusStoreException>().WithMessage("*corrupted*");
    }

    #endregion

    #region DateTimeOffset Properties

    [Theory]
    [InlineData("CreatedAt", TusAzureMetadata.CreatedDateKey)]
    [InlineData("ExpiresAt", TusAzureMetadata.ExpirationKey)]
    [InlineData("FinishedExpiresAt", TusAzureMetadata.FinishedExpirationKey)]
    public void should_round_trip_clear_and_ignore_invalid_timestamp_property(string propertyName, string expectedKey)
    {
        var date = new DateTimeOffset(2024, 6, 15, 10, 30, 0, TimeSpan.Zero);

        // missing -> null
        var (dict, metadata) = _FromAzure();
        _GetTimestamp(metadata, propertyName).Should().BeNull();

        // set -> reads back and writes expected backing key
        _SetTimestamp(metadata, propertyName, date);
        _GetTimestamp(metadata, propertyName).Should().Be(date);
        dict.Should().ContainKey(expectedKey);

        // get from persisted ISO-8601 "O" value
        var (_, loaded) = _FromAzure((expectedKey, date.ToString("O")));
        _GetTimestamp(loaded, propertyName).Should().Be(date);

        // set to null -> removes backing key
        _SetTimestamp(metadata, propertyName, null);
        _GetTimestamp(metadata, propertyName).Should().BeNull();
        dict.Should().NotContainKey(expectedKey);

        // invalid stored date -> null
        var (_, invalid) = _FromAzure((expectedKey, "invalid-date"));
        _GetTimestamp(invalid, propertyName).Should().BeNull();
    }

    [Fact]
    public void should_keep_the_finished_deadline_apart_from_the_expiration_tusdotnet_writes()
    {
        // given
        var expiration = new DateTimeOffset(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        var deadline = expiration.AddDays(7);
        var (_, metadata) = _FromAzure();

        // when
        metadata.ExpiresAt = expiration;
        metadata.FinishedExpiresAt = deadline;

        // then - each has an entry of its own, and the deadline survives the round trip to blob metadata
        var read = TusAzureMetadata.FromAzure(metadata.ToAzure());
        read.ExpiresAt.Should().Be(expiration);
        read.FinishedExpiresAt.Should().Be(deadline);
        metadata.ToAzure().Should().ContainKey("tus_finished_expiration");

        // when - the deadline is cleared
        read.FinishedExpiresAt = null;

        // then - its entry is gone and the other is untouched
        read.ToAzure().Should().NotContainKey(TusAzureMetadata.FinishedExpirationKey);
        read.ExpiresAt.Should().Be(expiration);
    }

    #endregion

    #region Non-Negative Long Properties

    [Theory]
    [InlineData("UploadLength", TusAzureMetadata.UploadLengthKey, 12_345L, "12345", "67890", 67_890L)]
    [InlineData("LastChunkOffset", TusAzureMetadata.LastChunkOffsetKey, 4_096L, "4096", "100", 100L)]
    public void should_round_trip_and_clear_non_negative_long_property(
        string propertyName,
        string expectedKey,
        long setValue,
        string expectedRaw,
        string rawToRead,
        long expectedRead
    )
    {
        // set -> reads back and stores raw decimal string
        var (dict, metadata) = _FromAzure();
        _SetLong(metadata, propertyName, setValue);
        _GetLong(metadata, propertyName).Should().Be(setValue);
        dict.Should().ContainKey(expectedKey).WhoseValue.Should().Be(expectedRaw);

        // get from persisted string
        var (_, loaded) = _FromAzure((expectedKey, rawToRead));
        _GetLong(loaded, propertyName).Should().Be(expectedRead);

        // set to null -> removes backing key
        _SetLong(metadata, propertyName, null);
        _GetLong(metadata, propertyName).Should().BeNull();
        dict.Should().NotContainKey(expectedKey);
    }

    [Theory]
    [InlineData("UploadLength", TusAzureMetadata.UploadLengthKey, null)]
    [InlineData("UploadLength", TusAzureMetadata.UploadLengthKey, "-1")]
    [InlineData("UploadLength", TusAzureMetadata.UploadLengthKey, "not-a-number")]
    [InlineData("LastChunkOffset", TusAzureMetadata.LastChunkOffsetKey, null)]
    [InlineData("LastChunkOffset", TusAzureMetadata.LastChunkOffsetKey, "-5")]
    [InlineData("LastChunkOffset", TusAzureMetadata.LastChunkOffsetKey, "not-a-number")]
    public void should_return_null_for_missing_negative_or_invalid_long_property(
        string propertyName,
        string key,
        string? storedValue
    )
    {
        // given - missing, legacy negative Creation-Defer-Length sentinel (-1), or non-numeric values read as unknown
        var (_, metadata) = storedValue is null ? _FromAzure() : _FromAzure((key, storedValue));

        // when / then
        _GetLong(metadata, propertyName).Should().BeNull();
    }

    #endregion

    #region String Properties

    [Theory]
    [InlineData("ConcatType", TusAzureMetadata.ConcatTypeKey, "final", "partial")]
    [InlineData("LastChunkChecksum", TusAzureMetadata.LastChunkChecksumKey, "abc123xyz", "checksum123")]
    public void should_round_trip_and_clear_string_property(
        string propertyName,
        string expectedKey,
        string setValue,
        string readValue
    )
    {
        // missing -> null
        var (dict, metadata) = _FromAzure();
        _GetString(metadata, propertyName).Should().BeNull();

        // set -> reads back and writes backing key
        _SetString(metadata, propertyName, setValue);
        _GetString(metadata, propertyName).Should().Be(setValue);
        dict.Should().ContainKey(expectedKey);

        // get from persisted entry
        var (_, loaded) = _FromAzure((expectedKey, readValue));
        _GetString(loaded, propertyName).Should().Be(readValue);

        // set to null -> removes backing key
        _SetString(metadata, propertyName, null);
        _GetString(metadata, propertyName).Should().BeNull();
        dict.Should().NotContainKey(expectedKey);
    }

    [Fact]
    public void should_remove_last_chunk_checksum_when_set_to_empty()
    {
        // given
        var (dict, metadata) = _FromAzure((TusAzureMetadata.LastChunkChecksumKey, "checksum"));

        // when
        metadata.LastChunkChecksum = string.Empty;

        // then
        metadata.LastChunkChecksum.Should().BeNull();
        dict.Should().NotContainKey(TusAzureMetadata.LastChunkChecksumKey);
    }

    #endregion

    #region PartialUploads Property

    [Fact]
    public void should_round_trip_partial_uploads_and_return_null_when_missing()
    {
        // missing -> null
        var (dict, metadata) = _FromAzure();
        metadata.PartialUploads.Should().BeNull();

        // set -> comma-joined string
        metadata.PartialUploads = ["id1", "id2", "id3"];
        metadata.PartialUploads.Should().BeEquivalentTo(["id1", "id2", "id3"]);
        dict[TusAzureMetadata.PartialUploadsKey].Should().Be("id1,id2,id3");

        // get from persisted comma-separated string
        var (_, loaded) = _FromAzure((TusAzureMetadata.PartialUploadsKey, "upload1,upload2"));
        loaded.PartialUploads.Should().BeEquivalentTo(["upload1", "upload2"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_remove_partial_uploads_when_cleared(bool useEmptyArray)
    {
        // given
        var (dict, metadata) = _FromAzure((TusAzureMetadata.PartialUploadsKey, "id1,id2"));

        // when
        metadata.PartialUploads = useEmptyArray ? [] : null;

        // then
        metadata.PartialUploads.Should().BeNull();
        dict.Should().NotContainKey(TusAzureMetadata.PartialUploadsKey);
    }

    [Fact]
    public void should_forget_the_deletion_of_partial_uploads_and_keep_their_ids_when_it_is_done()
    {
        // given
        var (dict, metadata) = _FromAzure((TusAzureMetadata.PartialUploadsKey, "id1,id2"));
        metadata.DeletesPartials.Should().BeFalse();
        metadata.DeletesPartials = true;
        TusAzureMetadata.FromAzure(dict).DeletesPartials.Should().BeTrue();

        // when
        metadata.DeletesPartials = false;

        // then
        metadata.DeletesPartials.Should().BeFalse();
        dict.Should().ContainSingle().Which.Key.Should().Be(TusAzureMetadata.PartialUploadsKey);
    }

    #endregion

    #region LastChunkBlocks Property

    [Fact]
    public void should_round_trip_last_chunk_blocks_as_constant_size_triple()
    {
        // missing -> null
        var (dict, metadata) = _FromAzure();
        metadata.LastChunkBlocks.Should().BeNull();

        // set -> serialized value stays constant-size regardless of the block count, so the
        // tracking can never approach Azure's 8 KB blob-metadata cap
        metadata.LastChunkBlocks = new TusStagedBlocks("1a2b3c4d", FirstIndex: 3, Count: 250_000);
        metadata.LastChunkBlocks.Should().Be(new TusStagedBlocks("1a2b3c4d", 3, 250_000));
        dict[TusAzureMetadata.LastChunkBlocksKey].Should().Be("1a2b3c4d:3:250000");

        // get from persisted triple
        var (_, loaded) = _FromAzure((TusAzureMetadata.LastChunkBlocksKey, "deadbeef:0:3"));
        loaded.LastChunkBlocks.Should().Be(new TusStagedBlocks("deadbeef", 0, 3));
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("token:1")]
    [InlineData("token:1:2:3")]
    [InlineData(":1:2")]
    [InlineData("token:x:2")]
    [InlineData("token:1:x")]
    [InlineData("token:-1:2")]
    [InlineData("token:1:0")]
    [InlineData("token:1:-2")]
    public void should_return_null_when_last_chunk_blocks_is_malformed(string storedValue)
    {
        // given - corrupted metadata must degrade to "no staged chunk" rather than throw
        var (_, metadata) = _FromAzure((TusAzureMetadata.LastChunkBlocksKey, storedValue));

        // when / then
        metadata.LastChunkBlocks.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_remove_last_chunk_blocks_when_cleared(bool useEmptyRange)
    {
        // given
        var (dict, metadata) = _FromAzure((TusAzureMetadata.LastChunkBlocksKey, "deadbeef:0:2"));

        // when
        metadata.LastChunkBlocks = useEmptyRange ? new TusStagedBlocks("deadbeef", 0, Count: 0) : null;

        // then
        metadata.LastChunkBlocks.Should().BeNull();
        dict.Should().NotContainKey(TusAzureMetadata.LastChunkBlocksKey);
    }

    #endregion

    #region Constants

    [Fact]
    public void should_have_expected_constant_values()
    {
        TusAzureMetadata.UploadLengthKey.Should().Be("tus_upload_length");
        TusAzureMetadata.ExpirationKey.Should().Be("tus_expiration");
        TusAzureMetadata.CreatedDateKey.Should().Be("tus_created");
        TusAzureMetadata.ConcatTypeKey.Should().Be("tus_concat_type");
        TusAzureMetadata.PartialUploadsKey.Should().Be("tus_partial_uploads");
        TusAzureMetadata.DeletePartialsKey.Should().Be("tus_delete_partials");
        TusAzureMetadata.RawMetadataKey.Should().Be("tus_metadata");
        TusAzureMetadata.LastChunkBlocksKey.Should().Be("tus_last_chunk_blocks");
        TusAzureMetadata.LastChunkChecksumKey.Should().Be("tus_last_chunk_checksum");
        TusAzureMetadata.LastChunkOffsetKey.Should().Be("tus_last_chunk_offset");
    }

    #endregion

    #region Helper Methods

    private static (Dictionary<string, string> Dict, TusAzureMetadata Metadata) _FromAzure(
        params (string Key, string Value)[] entries
    )
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            dict[key] = value;
        }

        return (dict, TusAzureMetadata.FromAzure(dict));
    }

    private static DateTimeOffset? _GetTimestamp(TusAzureMetadata metadata, string propertyName) =>
        propertyName switch
        {
            "CreatedAt" => metadata.CreatedAt,
            "ExpiresAt" => metadata.ExpiresAt,
            "FinishedExpiresAt" => metadata.FinishedExpiresAt,
            _ => throw new ArgumentOutOfRangeException(nameof(propertyName)),
        };

    private static void _SetTimestamp(TusAzureMetadata metadata, string propertyName, DateTimeOffset? value)
    {
        switch (propertyName)
        {
            case "CreatedAt":
                metadata.CreatedAt = value;
                break;
            case "ExpiresAt":
                metadata.ExpiresAt = value;
                break;
            case "FinishedExpiresAt":
                metadata.FinishedExpiresAt = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(propertyName));
        }
    }

    private static long? _GetLong(TusAzureMetadata metadata, string propertyName) =>
        propertyName switch
        {
            "UploadLength" => metadata.UploadLength,
            "LastChunkOffset" => metadata.LastChunkOffset,
            _ => throw new ArgumentOutOfRangeException(nameof(propertyName)),
        };

    private static void _SetLong(TusAzureMetadata metadata, string propertyName, long? value)
    {
        switch (propertyName)
        {
            case "UploadLength":
                metadata.UploadLength = value;
                break;
            case "LastChunkOffset":
                metadata.LastChunkOffset = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(propertyName));
        }
    }

    private static string? _GetString(TusAzureMetadata metadata, string propertyName) =>
        propertyName switch
        {
            "ConcatType" => metadata.ConcatType,
            "LastChunkChecksum" => metadata.LastChunkChecksum,
            _ => throw new ArgumentOutOfRangeException(nameof(propertyName)),
        };

    private static void _SetString(TusAzureMetadata metadata, string propertyName, string? value)
    {
        switch (propertyName)
        {
            case "ConcatType":
                metadata.ConcatType = value;
                break;
            case "LastChunkChecksum":
                metadata.LastChunkChecksum = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(propertyName));
        }
    }

    #endregion
}
