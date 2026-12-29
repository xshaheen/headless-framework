// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Testing.Tests;
using Headless.Xml;

namespace Tests.Xml;

public sealed class XmlHelperTests : TestBase
{
    public static TheoryData<string, bool> Documents =>
        new()
        {
            { "<order><line sku=\"a\">1</line></order>", true },
            { "<?xml version=\"1.0\"?><!-- note --><order />", true },
            { "", false },
            { "plain text", false },
            { "<order><line></order>", false },
            { "<first /><second />", false },
            // XML 1.0 forbids this character even as a reference.
            { "<order>&#x1;</order>", false },
            // The DTD is skipped, so its entity is never defined and the reference to it is an error.
            { "<!DOCTYPE order [<!ENTITY big \"expanded\">]><order>&big;</order>", false },
            { "<!DOCTYPE order SYSTEM \"file:///does/not/exist.dtd\"><order />", true },
        };

    [Theory]
    [MemberData(nameof(Documents))]
    public void should_check_well_formedness(string text, bool expected)
    {
        using var stream = _Stream(text);

        XmlHelper.IsValidXml(text).Should().Be(expected);
        XmlHelper.IsValidXml(stream).Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(Documents))]
    public async Task should_check_well_formedness_asynchronously(string text, bool expected)
    {
        await using var stream = _Stream(text);

        (await XmlHelper.IsValidXmlAsync(text, AbortToken)).Should().Be(expected);
        (await XmlHelper.IsValidXmlAsync(stream, AbortToken)).Should().Be(expected);
    }

    [Fact]
    public async Task should_stop_an_asynchronous_check_when_it_is_cancelled()
    {
        const string text = "<order />";
        var cancelled = new CancellationToken(canceled: true);

        var checkText = () => XmlHelper.IsValidXmlAsync(text, cancelled);
        var checkStream = async () =>
        {
            await using var stream = _Stream(text);
            await XmlHelper.IsValidXmlAsync(stream, cancelled);
        };

        await checkText.Should().ThrowAsync<OperationCanceledException>();
        await checkStream.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_encode_with_custom_writer_settings_without_requiring_async_or_auto_conformance()
    {
        // given - caller settings leave Async=false and ConformanceLevel=Document (defaults)
        var defaultSettings = new System.Xml.XmlWriterSettings { CheckCharacters = false };
        var asyncDocumentSettings = new System.Xml.XmlWriterSettings { Async = true };

        // when
        var encoded1 = await XmlHelper.XmlEncodeAsync("hello & <world> 😀", defaultSettings, AbortToken);
        var encoded2 = await XmlHelper.XmlEncodeAsIsAsync("hello & <world>", asyncDocumentSettings, AbortToken);

        // then - encoding succeeds and caller's settings objects are not mutated
        encoded1.Should().Be("hello &amp; &lt;world&gt; 😀");
        encoded2.Should().Be("hello &amp; &lt;world&gt;");
        defaultSettings.Async.Should().BeFalse();
        defaultSettings.ConformanceLevel.Should().Be(System.Xml.ConformanceLevel.Document);
        asyncDocumentSettings.ConformanceLevel.Should().Be(System.Xml.ConformanceLevel.Document);
    }

    private static MemoryStream _Stream(string text)
    {
        return new MemoryStream(Encoding.UTF8.GetBytes(text));
    }
}
