// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.IO;

namespace Tests.IO;

public sealed class FileNamesTests
{
    [Theory]
    [InlineData("_", "_")]
    [InlineData("hello-word", "hello-word")]
    // Remove invalid file name chars
    [InlineData("/hello/-/word/", "hello - word")]
    [InlineData("/hello/-/word/.png", "hello - word.png")]
    [InlineData("%hello\nword___)..", "%hello word___)")]
    [InlineData("شاهين", "شاهين")]
    // Remove duplicated spaces
    [InlineData("hello   \n\t word", "hello word")]
    // HTML encode
    [InlineData("<>@hello \n   word&", "@hello word&amp;")]
    [InlineData("<>@hello \n   word&.png", "@hello word&amp;.png")]
    [InlineData("doc.a&b", "doc.a&amp;b")]
    // Invalid characters in the extension must not survive verbatim
    [InlineData("report.p*ng", "report.png")]
    [InlineData("archive.ta?r", "archive.tar")]
    [InlineData("log.tx|t", "log.txt")]
    [InlineData("report.a:b", "report.ab")]
    // Path traversal, reserved Windows device names, trailing spaces/dots, C1 controls, bidi overrides
    [InlineData(".", "")]
    [InlineData("..", "")]
    [InlineData("...", "")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("nul", "_nul")]
    [InlineData("com0.txt", "_com0.txt")]
    [InlineData("com1.tar.gz", "_com1.tar.gz")]
    [InlineData("COM\u00B9.txt", "_COM&#185;.txt")]
    [InlineData("LPT\u00B3.txt", "_LPT&#179;.txt")]
    [InlineData("CONIN$.txt", "_CONIN$.txt")]
    [InlineData("CONOUT$", "_CONOUT$")]
    [InlineData("report.pdf ", "report.pdf")]
    [InlineData("report.???", "report")]
    [InlineData("report...", "report")]
    [InlineData("invoice_\u202Efdp.exe", "invoice_fdp.exe")]
    [InlineData("file.tx\u202Et", "file.txt")]
    [InlineData("file\u0085name.txt", "filename.txt")]
    [InlineData("file\u009Bname.txt", "filename.txt")]
    [InlineData("file\u007Fname.txt", "filename.txt")]
    public void should_sanitize_as_expected_when_use_sanitize_file_name_method(string name, string expected)
    {
        // when
        var result = FileNames.SanitizeFileName(name);

        // then
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("<>@hello \n   word&.png", "_123", "@hello word&amp;.png", "hello_word_123.png")]
    [InlineData("folder/report final (v1).pdf", "_42", "folder report final (v1).pdf", "folder_report_final_v1_42.pdf")]
    // Invalid characters in the extension must not survive verbatim into either derived name
    [InlineData("report.p*ng", "_7", "report.png", "report_7.png")]
    // Accented characters, apostrophes, emoji, and extensions with '&' normalize cleanly before HTML encoding
    [InlineData("café.png", "_1", "caf&#233;.png", "cafe_1.png")]
    [InlineData("O'Brien.pdf", "_1", "O&#39;Brien.pdf", "O_Brien_1.pdf")]
    [InlineData("hello 😀.png", "_1", "hello &#128512;.png", "hello_1.png")]
    [InlineData("doc.a&b", "_1", "doc.a&amp;b", "doc_1.a&b")]
    // OS-unsafe names, trailing dots/spaces, spaces in extensions, bidi overrides, and C1 controls
    [InlineData("report.pdf ", "_1", "report.pdf", "report_1.pdf")]
    [InlineData("report.???", "_1", "report", "report_1")]
    [InlineData("report...", "_1", "report", "report_1")]
    [InlineData("report.a:b", "_1", "report.ab", "report_1.ab")]
    [InlineData("report.a\\b", "_1", "report.a b", "report_a_b_1")]
    [InlineData("invoice_\u202Efdp.exe", "_1", "invoice_fdp.exe", "invoice_fdp_1.exe")]
    [InlineData("file.tx\u202Et", "_1", "file.txt", "file_1.txt")]
    [InlineData("file\u0085name.txt", "_1", "filename.txt", "filename_1.txt")]
    [InlineData("file\u009Bname.txt", "_1", "filename.txt", "filename_1.txt")]
    [InlineData("CON.txt", "_1", "_CON.txt", "CON_1.txt")]
    [InlineData("CON.txt", "", "_CON.txt", "_CON.txt")]
    [InlineData("..", "_1", "", "_1")]
    public void should_generate_trusted_file_names_with_suffix_as_expected(
        string untrustedName,
        string randomSuffix,
        string expectedDisplayName,
        string expectedUniqueSaveName
    )
    {
        // when
        var (trustedDisplayName, uniqueSaveName) = FileNames.GetTrustedFileName(untrustedName, randomSuffix);

        // then
        trustedDisplayName.Should().Be(expectedDisplayName);
        uniqueSaveName.Should().Be(expectedUniqueSaveName);
    }

    [Fact]
    public void should_strip_unpaired_surrogates_without_throwing()
    {
        // given - build at runtime so attribute metadata encoding does not replace lone surrogates with U+FFFD
        var loneHigh = new string(['\uD800', '.', 't', 'x', 't']);
        var loneLow = new string(['a', '\uDC00', 'b', '.', 't', 'x', 't']);
        var loneInExt = new string(['a', '.', 't', '\uD800', 'x', 't']);

        // when
        var (highDisplay, highSave) = FileNames.GetTrustedFileName(loneHigh, "_1");
        var (lowDisplay, lowSave) = FileNames.GetTrustedFileName(loneLow, "_1");
        var (extDisplay, extSave) = FileNames.GetTrustedFileName(loneInExt, "_1");

        // then
        highDisplay.Should().Be(".txt");
        highSave.Should().Be("_1.txt");
        lowDisplay.Should().Be("ab.txt");
        lowSave.Should().Be("ab_1.txt");
        extDisplay.Should().Be("a.txt");
        extSave.Should().Be("a_1.txt");
    }

    [Fact]
    public void should_cap_overlong_file_names_without_splitting_surrogate_pairs()
    {
        // given - 249 ASCII bytes + 4-byte emoji + 4-byte ".txt" = 257 bytes (> 255), so truncation lands mid-emoji
        var asciiLong = new string('a', 500) + ".txt";
        var surrogateBoundary = new string('a', 249) + "😀.txt";

        // when
        var sanitized = FileNames.SanitizeFileName(asciiLong);
        var (displayName, uniqueSaveName) = FileNames.GetTrustedFileName(asciiLong, "_1");
        var (surrogateDisplay, surrogateUnique) = FileNames.GetTrustedFileName(surrogateBoundary, "_1");

        // then
        Encoding.UTF8.GetByteCount(sanitized).Should().BeLessThanOrEqualTo(255);
        sanitized.Should().EndWith(".txt");
        Encoding.UTF8.GetByteCount(displayName).Should().BeLessThanOrEqualTo(255);
        displayName.Should().EndWith(".txt");
        Encoding.UTF8.GetByteCount(uniqueSaveName).Should().BeLessThanOrEqualTo(255);
        uniqueSaveName.Should().EndWith("_1.txt");
        surrogateDisplay.Should().Be(new string('a', 249) + ".txt");
        surrogateUnique.Should().Be(new string('a', 249) + "_1.txt");
        Encoding.UTF8.GetByteCount(surrogateUnique).Should().BeLessThanOrEqualTo(255);
    }

    [Fact]
    public void should_cap_unique_save_name_when_extension_or_suffix_is_near_255_bytes()
    {
        // given
        var nearCapExt = "a." + new string('x', 254);
        var withExplicitSuffix = "a." + new string('x', 250);
        var multiByteExt = "a." + string.Concat(Enumerable.Repeat("😀", 63));

        // when
        var (autoDisplay, autoSave) = FileNames.GetTrustedFileName(nearCapExt);
        var (_, explicitSave) = FileNames.GetTrustedFileName(withExplicitSuffix, "_1234567");
        var (_, tightSuffixSave) = FileNames.GetTrustedFileName(withExplicitSuffix, new string('s', 254));
        var (_, overlongSuffixSave) = FileNames.GetTrustedFileName("a.txt", new string('s', 300));
        var (_, emojiExtSave) = FileNames.GetTrustedFileName(multiByteExt, "_1234567");

        // then
        Encoding.UTF8.GetByteCount(autoDisplay).Should().BeLessThanOrEqualTo(255);
        Encoding.UTF8.GetByteCount(autoSave).Should().BeLessThanOrEqualTo(255);
        Encoding.UTF8.GetByteCount(explicitSave).Should().BeLessThanOrEqualTo(255);
        explicitSave.Should().StartWith("_1234567.");
        Encoding.UTF8.GetByteCount(tightSuffixSave).Should().BeLessThanOrEqualTo(255);
        tightSuffixSave.Should().Be("a" + new string('s', 254));
        Encoding.UTF8.GetByteCount(overlongSuffixSave).Should().BeLessThanOrEqualTo(255);
        overlongSuffixSave.Should().Be(new string('s', 255));
        Encoding.UTF8.GetByteCount(emojiExtSave).Should().BeLessThanOrEqualTo(255);
        emojiExtSave.Should().StartWith("a_1234567.");
        emojiExtSave.EnumerateRunes().Should().NotContain(Rune.ReplacementChar);
    }

    [Fact]
    public void should_generate_trusted_file_names_with_random_suffix()
    {
        // when
        var (trustedDisplayName, uniqueSaveName) = FileNames.GetTrustedFileName("<bad> name.png");

        // then
        trustedDisplayName.Should().Be("bad name.png");

        uniqueSaveName.Should().StartWith("bad_name_");
        uniqueSaveName.Should().EndWith(".png");

        var suffix = uniqueSaveName.Substring(
            "bad_name_".Length,
            uniqueSaveName.Length - "bad_name_".Length - ".png".Length
        );

        suffix.Should().NotBeNullOrEmpty();
        suffix.All(char.IsDigit).Should().BeTrue();
        suffix.Length.Should().BeGreaterThanOrEqualTo(7);
    }

    [Fact]
    public void should_reject_an_empty_untrusted_name()
    {
        // when
        var act = () => FileNames.GetTrustedFileName("");

        // then
        act.Should().Throw<ArgumentException>();
    }
}
