// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Media.Indexing;
using Headless.Testing.Tests;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;

namespace Tests;

public sealed class BoundedPdfFilterProviderTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_count_the_same_lzw_decoded_length_as_pdfpig_when_early_change_varies(bool isEarlyChange)
    {
        // given: two compressed runs separated by a clear code, long enough to fill the table and reach 12-bit codes
        var first = _Text(seed: 1, words: 40_000);
        var second = _Text(seed: 2, words: 2_000);
        int[] codes =
        [
            LzwTestEncoder.ClearTable,
            .. LzwTestEncoder.Compress(first),
            LzwTestEncoder.ClearTable,
            .. LzwTestEncoder.Compress(second),
            LzwTestEncoder.EndOfData,
        ];
        codes.Max().Should().BeGreaterThan(2047, "the stream must reach 12-bit codes");
        var encoded = LzwTestEncoder.Pack(codes, isEarlyChange);
        var expected = new LzwFilter()
            .Decode(encoded, _LzwDictionary(isEarlyChange), DefaultFilterProvider.Instance, 0)
            .Length;

        // when
        var counted = BoundedPdfFilterProvider.LzwDecodedLength(encoded, isEarlyChange, long.MaxValue);

        // then
        expected.Should().Be(first.Length + second.Length);
        counted.Should().Be(expected);
    }

    [Fact]
    public void should_stop_counting_an_lzw_stream_once_it_passes_the_limit()
    {
        // given: a stream that decodes to 1 GiB
        var encoded = LzwTestEncoder.Pack(LzwTestEncoder.Bomb((byte)' ', 1L << 30));

        // when
        var counted = BoundedPdfFilterProvider.LzwDecodedLength(encoded, isEarlyChange: true, limit: 1024 * 1024);

        // then: the count stops within one code of the limit instead of reaching the full size
        counted.Should().BeInRange((1024 * 1024) + 1, (1024 * 1024) + 4096);
    }

    [Fact]
    public void should_refuse_an_lzw_stream_past_the_provider_limit_before_pdfpig_decodes_it()
    {
        // given: a provider bounded at 1 MiB and a stream that decodes to 2 MiB
        var provider = new BoundedPdfFilterProvider(1024 * 1024);
        var dictionary = _LzwDictionary(isEarlyChange: true);
        var filter = provider.GetFilters(dictionary).Should().ContainSingle().Subject;
        var encoded = LzwTestEncoder.Pack(LzwTestEncoder.Bomb((byte)' ', 2L * 1024 * 1024));

        // when
        var act = () => filter.Decode(encoded, dictionary, provider, 0);

        // then
        act.Should().Throw<InvalidDataException>().WithMessage("*LZW*");
    }

    [Fact]
    public void should_leave_a_truncated_lzw_stream_to_fail_in_pdfpig()
    {
        // given: a stream cut off before its end-of-data code, which PdfPig rejects
        var encoded = LzwTestEncoder.Pack([LzwTestEncoder.ClearTable, .. LzwTestEncoder.Compress("abcabcabc"u8)]);
        var provider = new BoundedPdfFilterProvider(1024 * 1024);
        var dictionary = _LzwDictionary(isEarlyChange: true);
        var filter = provider.GetFilters(dictionary).Should().ContainSingle().Subject;

        // when
        var act = () => filter.Decode(encoded, dictionary, provider, 0);

        // then: PdfPig's own error, not the size limit
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void should_refuse_a_run_length_stream_past_the_provider_limit()
    {
        // given: 16,385 pairs of (0x81, ' ') decode to 16,385 * 128 = 2,097,280 bytes (> 1 MiB)
        var provider = new BoundedPdfFilterProvider(1024 * 1024);
        var dictionary = new DictionaryToken(
            new Dictionary<NameToken, IToken> { [NameToken.Filter] = NameToken.RunLengthDecode }
        );
        var filter = provider.GetFilters(dictionary).Should().ContainSingle().Subject;
        var encoded = new byte[(16_385 * 2) + 1];

        for (var i = 0; i < 16_385; i++)
        {
            encoded[i * 2] = 0x81; // repeat next byte 128 times (257 - 129)
            encoded[(i * 2) + 1] = (byte)' ';
        }

        encoded[^1] = 128; // EOD

        // when
        var act = () => filter.Decode(encoded, dictionary, provider, 0);

        // then
        act.Should().Throw<InvalidDataException>().WithMessage("*RunLength*");
    }

    [Fact]
    public void should_decode_a_valid_run_length_stream_within_the_limit()
    {
        var provider = new BoundedPdfFilterProvider(1024);
        var dictionary = new DictionaryToken(
            new Dictionary<NameToken, IToken> { [NameToken.Filter] = NameToken.RunLengthDecode }
        );
        var filter = provider.GetFilters(dictionary).Should().ContainSingle().Subject;
        // Literal run of 2 bytes ("Hi") + repeat run of 3 '!' (257 - 254 = 3) + EOD
        byte[] encoded = [1, (byte)'H', (byte)'i', 254, (byte)'!', 128];

        var decoded = filter.Decode(encoded, dictionary, provider, 0);

        Encoding.ASCII.GetString(decoded.Span).Should().Be("Hi!!!");
    }

    [Theory]
    [InlineData(16_000, 1_000)] // ~1.9 MiB output bitmap (> 1 MiB limit)
    [InlineData(200_000, 1)] // ~1.6 MiB working row buffers even for 1 row (> 1 MiB limit)
    public void should_refuse_a_ccitt_fax_stream_whose_dimensions_exceed_the_limit(int columns, int rows)
    {
        var provider = new BoundedPdfFilterProvider(1024 * 1024);
        var dictionary = new DictionaryToken(
            new Dictionary<NameToken, IToken>
            {
                [NameToken.Filter] = NameToken.CcittfaxDecode,
                [NameToken.DecodeParms] = new DictionaryToken(
                    new Dictionary<NameToken, IToken>
                    {
                        [NameToken.Columns] = new NumericToken(columns),
                        [NameToken.Rows] = new NumericToken(rows),
                    }
                ),
            }
        );
        var filter = provider.GetFilters(dictionary).Should().ContainSingle().Subject;

        // when
        var act = () => filter.Decode(new byte[] { 0x00, 0x01 }, dictionary, provider, 0);

        // then
        act.Should().Throw<InvalidDataException>().WithMessage("*CCITTFax*");
    }

    [Fact]
    public void should_refuse_a_flate_or_lzw_stream_whose_predictor_row_buffers_exceed_the_limit()
    {
        var provider = new BoundedPdfFilterProvider(1024 * 1024);
        var predictorParms = new DictionaryToken(
            new Dictionary<NameToken, IToken>
            {
                [NameToken.Predictor] = new NumericToken(12),
                [NameToken.Columns] = new NumericToken(600_000), // 2 * 600,000 = 1.2 MB > 1 MiB limit
                [NameToken.Colors] = new NumericToken(1),
                [NameToken.BitsPerComponent] = new NumericToken(8),
            }
        );

        var flateDict = new DictionaryToken(
            new Dictionary<NameToken, IToken>
            {
                [NameToken.Filter] = NameToken.FlateDecode,
                [NameToken.DecodeParms] = predictorParms,
            }
        );
        var flateFilter = provider.GetFilters(flateDict).Should().ContainSingle().Subject;
        using var compressed = new MemoryStream();
        using (
            var zlib = new System.IO.Compression.ZLibStream(
                compressed,
                System.IO.Compression.CompressionLevel.Fastest,
                leaveOpen: true
            )
        )
        {
            zlib.Write([0x00, 0x41]);
        }

        var actFlate = () => flateFilter.Decode(compressed.ToArray(), flateDict, provider, 0);
        actFlate.Should().Throw<InvalidDataException>().WithMessage("*Flate*");

        var lzwDict = new DictionaryToken(
            new Dictionary<NameToken, IToken>
            {
                [NameToken.Filter] = NameToken.LzwDecode,
                [NameToken.DecodeParms] = predictorParms,
            }
        );
        var lzwFilter = provider.GetFilters(lzwDict).Should().ContainSingle().Subject;
        var lzwEncoded = LzwTestEncoder.Pack([LzwTestEncoder.ClearTable, 0, 65, LzwTestEncoder.EndOfData]);

        var actLzw = () => lzwFilter.Decode(lzwEncoded, lzwDict, provider, 0);
        actLzw.Should().Throw<InvalidDataException>().WithMessage("*LZW*");
    }

    private static DictionaryToken _LzwDictionary(bool isEarlyChange)
    {
        return new DictionaryToken(
            new Dictionary<NameToken, IToken>
            {
                [NameToken.Filter] = NameToken.LzwDecode,
                [NameToken.DecodeParms] = new DictionaryToken(
                    new Dictionary<NameToken, IToken>
                    {
                        [NameToken.EarlyChange] = new NumericToken(isEarlyChange ? 1 : 0),
                    }
                ),
            }
        );
    }

    private static byte[] _Text(int seed, int words)
    {
        string[] vocabulary =
        [
            "alpha",
            "beta",
            "gamma",
            "delta",
            "stream",
            "page",
            "text",
            "LZW",
            "(",
            ")",
            "Tj",
            "\n",
        ];
#pragma warning disable CA5394 // A seeded, non-cryptographic generator keeps the test input reproducible.
        var random = new Random(seed);
        var builder = new StringBuilder();

        for (var i = 0; i < words; i++)
        {
            builder.Append(vocabulary[random.Next(vocabulary.Length)]).Append(' ');
            builder.Append(random.Next(1000));
        }
#pragma warning restore CA5394

        return Encoding.ASCII.GetBytes(builder.ToString());
    }
}
