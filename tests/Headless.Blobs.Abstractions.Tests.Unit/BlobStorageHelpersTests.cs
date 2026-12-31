// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Headless.Blobs;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

public sealed class BlobStorageHelpersTests : TestBase
{
    #region NormalizePath Tests

    [Theory]
    [InlineData(null, null)]
    [InlineData("a/b/c", "a/b/c")]
    [InlineData("a\\b\\c", "a/b/c")]
    [InlineData("a/b\\c/d", "a/b/c/d")]
    [InlineData("", "")]
    [InlineData("\\", "/")]
    public void should_normalize_path_separators(string? path, string? expected)
    {
        BlobStorageHelpers.NormalizePath(path).Should().Be(expected);
    }

    #endregion

    #region Metadata Key Constants Tests

    [Fact]
    public void should_expose_expected_framework_metadata_keys_and_sidecar_detection()
    {
        BlobStorageHelpers.UploadDateMetadataKey.Should().Be("uploadDate");
        BlobStorageHelpers.ExtensionMetadataKey.Should().Be("extension");
        BlobStorageHelpers.IsSidecarKey("report.HLMETA").Should().BeTrue();
        BlobStorageHelpers.HasSidecarSegment("folder/report.hlmeta/file.txt").Should().BeTrue();
        BlobStorageHelpers.HasSidecarSegment("folder/report.txt").Should().BeFalse();
    }

    [Fact]
    public void should_strip_framework_metadata_keys_case_insensitively()
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["uploaddate"] = "2026-06-27T00:00:00.0000000Z",
            ["EXTENSION"] = ".txt",
            ["author"] = "blake",
        };

        var result = BlobStorageHelpers.ToUserMetadata(metadata);

        result.Should().ContainSingle();
        result!["author"].Should().Be("blake");
    }

    #endregion

    #region Continuation Token Tests

    [Fact]
    public void should_round_trip_continuation_token()
    {
        var token = BlobStorageHelpers.EncodeContinuationToken("folder/file.txt");

        BlobStorageHelpers.DecodeContinuationToken(token).Should().Be("folder/file.txt");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void should_decode_empty_continuation_token_as_null(string? token)
    {
        BlobStorageHelpers.DecodeContinuationToken(token).Should().BeNull();
    }

    #endregion

    #region Delete Counting Tests

    [Fact]
    public void should_count_deleted_bulk_results()
    {
        IReadOnlyCollection<BlobBulkResult> results =
        [
            BlobBulkResult.Succeeded(new BlobLocation("container", "a.txt")),
            BlobBulkResult.NotFound(new BlobLocation("container", "b.txt")),
        ];

        BlobStorageHelpers.CountDeletedOrThrow(results, "delete all").Should().Be(1);
    }

    [Fact]
    public void should_throw_when_bulk_delete_results_contain_failures()
    {
        IReadOnlyCollection<BlobBulkResult> results =
        [
            BlobBulkResult.Succeeded(new BlobLocation("container", "a.txt")),
            BlobBulkResult.Failed("container", "../escape.txt", new InvalidOperationException("boom")),
        ];

        var act = () => BlobStorageHelpers.CountDeletedOrThrow(results, "delete all");

        act.Should().Throw<AggregateException>().WithMessage("*1 blob*");
    }

    #endregion

    #region CreateGlobMatcher Tests

    [Theory]
    [InlineData("*.txt", "file.txt", true)]
    [InlineData("*.txt", "a/b/file.txt", true)]
    [InlineData("*.txt", "file.json", false)]
    [InlineData("file?.txt", "file1.txt", true)]
    [InlineData("file?.txt", "file12.txt", false)]
    [InlineData("file?.txt", "file.txt", false)]
    [InlineData("logs/*.log", "logs/app.log", true)]
    [InlineData("logs/*.log", "other/app.log", false)]
    [InlineData("exact.txt", "exact.txt", true)]
    [InlineData("exact.txt", "exact.txt.bak", false)]
    [InlineData("file[1].txt", "file[1].txt", true)]
    [InlineData("file[1].txt", "fileX.txt", false)]
    [InlineData("*.txt", "report.txt\n", false)]
    [InlineData("exact.txt", "exact.txt\n", false)]
    public void should_match_glob_pattern_against_whole_key(string pattern, string key, bool expected)
    {
        var matcher = BlobStorageHelpers.CreateGlobMatcher(pattern);

        matcher(key).Should().Be(expected);
    }

    [Fact]
    public void should_match_as_the_equivalent_regex_when_any_pattern_and_key()
    {
        // given - every short pattern and key over the wildcards, the characters a regex gives a meaning, and a line feed
        var patterns = _Strings("*?a\\\n", maxLength: 4).Concat(["[a]*", "a.*b", "*\u0661?", "**a**b**"]).ToList();
        var keys = _Strings("ab\\\n", maxLength: 5)
            .Concat(["[a]b", "a.b", "axb", "A", "\u0661a", new string('a', 1_024), new string('a', 1_024) + "b"])
            .ToList();
        var mismatches = new List<string>();

        // when
        foreach (var pattern in patterns)
        {
            var matcher = BlobStorageHelpers.CreateGlobMatcher(pattern);
            var regex = new Regex(
                $@"^{Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal)}\z",
                RegexOptions.NonBacktracking,
                Regex.InfiniteMatchTimeout
            );

            mismatches.AddRange(
                keys.Where(key => matcher(key) != regex.IsMatch(key))
                    .Select(key => $"pattern {Regex.Escape(pattern)}, key {Regex.Escape(key)}")
            );
        }

        // then
        mismatches.Should().BeEmpty();
    }

    [Fact]
    public void should_answer_when_pattern_has_many_wildcards_and_key_almost_matches()
    {
        // given - a backtracking matcher tries every way to share the key between the wildcards
        var matcher = BlobStorageHelpers.CreateGlobMatcher(string.Concat(Enumerable.Repeat("*a", 20)) + "b");

        // when & then
        matcher(new string('a', 1_024)).Should().BeFalse();
        matcher(new string('a', 1_024) + "b").Should().BeTrue();
    }

    private static IEnumerable<string> _Strings(string alphabet, int maxLength)
    {
        List<string> current = [""];

        for (var length = 0; length <= maxLength; length++)
        {
            foreach (var text in current)
            {
                yield return text;
            }

            current = [.. current.SelectMany(prefix => alphabet.Select(letter => prefix + letter))];
        }
    }

    #endregion

    #region GetLiteralPrefix Tests

    [Theory]
    [InlineData("logs/2024/*.log", "logs/2024/")]
    [InlineData("logs/file?.txt", "logs/file")]
    [InlineData("no-wildcard.txt", "no-wildcard.txt")]
    [InlineData("*.txt", "")]
    [InlineData("?abc", "")]
    [InlineData("a/b/c", "a/b/c")]
    public void should_return_literal_head_before_first_wildcard(string pattern, string expected)
    {
        BlobStorageHelpers.GetLiteralPrefix(pattern).Should().Be(expected);
    }

    #endregion

    #region GetPrefixDirectory Tests

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("reports", "")]
    [InlineData("/reports", "")]
    [InlineData("reports/", "reports/")]
    [InlineData("reports/2026", "reports/")]
    [InlineData("reports/2026/summary.txt", "reports/2026/")]
    public void should_return_the_prefix_directory_when_the_prefix_names_one(string? prefix, string expected)
    {
        BlobStorageHelpers.GetPrefixDirectory(prefix).Should().Be(expected);
    }

    #endregion

    #region BuildAttachmentContentDisposition Tests

    [Theory]
    [InlineData("q3 report.pdf", "attachment; filename=\"q3 report.pdf\"; filename*=UTF-8''q3%20report.pdf")]
    [InlineData(
        "تقرير مارس.pdf",
        "attachment; filename=\"_____ ____.pdf\"; filename*=UTF-8''%D8%AA%D9%82%D8%B1%D9%8A%D8%B1%20%D9%85%D8%A7%D8%B1%D8%B3.pdf"
    )]
    [InlineData("\U0001F600.png", "attachment; filename=\"_.png\"; filename*=UTF-8''%F0%9F%98%80.png")]
    public void should_format_attachment_content_disposition_with_fallback_and_filename_star(
        string fileName,
        string expectedHeader
    )
    {
        var header = BlobStorageHelpers.BuildAttachmentContentDisposition(fileName);

        header.Should().Be(expectedHeader);
        var parsed = ContentDispositionHeaderValue.Parse(header);
        parsed.DispositionType.Should().Be("attachment");
        parsed.FileNameStar.Should().Be(fileName);
    }

    [Fact]
    public void should_replace_quote_backslash_and_percent_in_the_fallback_when_the_name_contains_them()
    {
        const string fileName = "a\"b\\c%d.txt";

        var header = BlobStorageHelpers.BuildAttachmentContentDisposition(fileName);

        header.Should().StartWith("attachment; filename=\"a_b_c_d.txt\"; ");
        ContentDispositionHeaderValue.Parse(header).FileNameStar.Should().Be(fileName);
    }

    [Fact]
    public void should_reject_a_whitespace_name_when_building_content_disposition()
    {
        var act = () => BlobStorageHelpers.BuildAttachmentContentDisposition("  ");

        act.Should().Throw<ArgumentException>();
    }

    #endregion
}
