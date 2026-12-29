// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests.Core;

public sealed class StringUriExtensionsTests
{
    [Fact]
    public void should_ignore_question_mark_inside_fragment_when_remove_query_string()
    {
        // given
        const string url = "https://example.com/page#section?foo=1";

        // when
        var result = url.RemoveQueryString(out var queryString);

        // then
        result.Should().Be(url);
        queryString.Should().BeNull();
    }

    [Fact]
    public void should_preserve_fragment_following_query_string_when_remove_query_string()
    {
        // given
        const string url = "https://example.com/page?a=1#frag";

        // when
        var result = url.RemoveQueryString(out var queryString);

        // then
        result.Should().Be("https://example.com/page#frag");
        queryString.Should().Be("?a=1");
    }

    [Fact]
    public void should_split_query_string_without_fragment_when_remove_query_string()
    {
        // given
        const string url = "https://example.com/page?a=1&b=2";

        // when
        var result = url.RemoveQueryString(out var queryString);

        // then
        result.Should().Be("https://example.com/page");
        queryString.Should().Be("?a=1&b=2");
    }

    [Fact]
    public void should_return_null_when_url_is_null_for_remove_query_string()
    {
        // given
        const string? url = null;

        // when
        var result = url.RemoveQueryString(out var queryString);

        // then
        result.Should().BeNull();
        queryString.Should().BeNull();
    }
}
