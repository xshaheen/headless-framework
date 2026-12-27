// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Http;

namespace Tests.Http;

public sealed class BasicAuthenticationValueTests
{
    [Fact]
    public void should_create_basic_header_with_scheme_only_when_constructor()
    {
        // when
        var result = new BasicAuthenticationValue();

        // then
        result.Scheme.Should().Be("Basic");
        result.Parameter.Should().BeNull();
    }

    [Fact]
    public void should_encode_username_and_password_when_constructor()
    {
        // given
        const string userName = "user";
        const string password = "pass";
        var expectedParameter = Convert.ToBase64String("user:pass"u8);

        // when
        var result = new BasicAuthenticationValue(userName, password);

        // then
        result.Scheme.Should().Be("Basic");
        result.Parameter.Should().Be(expectedParameter);
    }

    [Fact]
    public void should_handle_empty_password_when_constructor()
    {
        // given
        const string userName = "user";
        const string password = "";
        var expectedParameter = Convert.ToBase64String("user:"u8);

        // when
        var result = new BasicAuthenticationValue(userName, password);

        // then
        result.Parameter.Should().Be(expectedParameter);
    }

    [Fact]
    public void should_handle_colon_in_password_when_constructor()
    {
        // given
        const string userName = "user";
        const string password = "pass:word:extra";
        var expectedParameter = Convert.ToBase64String("user:pass:word:extra"u8);

        // when
        var result = new BasicAuthenticationValue(userName, password);

        // then
        result.Parameter.Should().Be(expectedParameter);
    }

    [Fact]
    public void should_handle_special_characters_when_constructor()
    {
        // given
        const string userName = "user@domain.com";
        const string password = "p@$$w0rd!";
        var expectedParameter = Convert.ToBase64String(Encoding.UTF8.GetBytes("user@domain.com:p@$$w0rd!"));

        // when
        var result = new BasicAuthenticationValue(userName, password);

        // then
        result.Parameter.Should().Be(expectedParameter);
    }

    [Fact]
    public void should_encode_value_when_constructor_string_overload()
    {
        // given
        const string value = "user:pass";
        var expectedParameter = Convert.ToBase64String("user:pass"u8);

        // when
        var result = new BasicAuthenticationValue(value);

        // then
        result.Scheme.Should().Be("Basic");
        result.Parameter.Should().Be(expectedParameter);
    }

    [Fact]
    public void should_handle_unicode_characters_when_constructor()
    {
        // given
        const string userName = "用户";
        const string password = "密码";
        var expectedParameter = Convert.ToBase64String(Encoding.UTF8.GetBytes("用户:密码"));

        // when
        var result = new BasicAuthenticationValue(userName, password);

        // then
        result.Parameter.Should().Be(expectedParameter);
    }

    [Fact]
    public void should_be_basic_when_basic_scheme_constant()
    {
        BasicAuthenticationValue.BasicScheme.Should().Be("Basic");
    }

    [Fact]
    public void should_return_formatted_header_when_to_string()
    {
        // given
        var auth = new BasicAuthenticationValue("user", "pass");
        var expectedParameter = Convert.ToBase64String("user:pass"u8);

        // when
        var result = auth.ToString();

        // then
        result.Should().Be($"Basic {expectedParameter}");
    }

    [Fact]
    public void should_throw_for_null_username_when_constructor()
    {
        // when
        var act = () => new BasicAuthenticationValue(null!, "pass");

        // then
        act.Should().Throw<ArgumentNullException>().WithParameterName("userName");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_throw_for_empty_or_whitespace_username_when_constructor(string userName)
    {
        // when
        var act = () => new BasicAuthenticationValue(userName, "pass");

        // then
        act.Should().Throw<ArgumentException>().WithParameterName(nameof(userName));
    }

    [Theory]
    [InlineData("alice:admin")]
    [InlineData(":")]
    [InlineData("user:")]
    [InlineData(":user")]
    public void should_throw_for_colon_in_username_when_constructor(string userName)
    {
        // when
        var act = () => new BasicAuthenticationValue(userName, "pass");

        // then
        act.Should().Throw<ArgumentException>().WithParameterName(nameof(userName));
    }

    [Fact]
    public void should_throw_for_null_password_when_constructor()
    {
        // when
        var act = () => new BasicAuthenticationValue("user", null!);

        // then
        act.Should().Throw<ArgumentNullException>().WithParameterName("password");
    }

    [Fact]
    public void should_throw_for_null_value_when_constructor_string_overload()
    {
        // when
        var act = () => new BasicAuthenticationValue(null!);

        // then
        act.Should().Throw<ArgumentNullException>().WithParameterName("value");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_throw_for_empty_or_whitespace_value_when_constructor_string_overload(string value)
    {
        // when
        var act = () => new BasicAuthenticationValue(value);

        // then
        act.Should().Throw<ArgumentException>().WithParameterName(nameof(value));
    }

    [Theory]
    [InlineData("user:pass:accountId")]
    [InlineData(":pass")]
    public void should_encode_value_with_colons_when_constructor_string_overload(string value)
    {
        // given
        var expectedParameter = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

        // when
        var result = new BasicAuthenticationValue(value);

        // then
        result.Scheme.Should().Be("Basic");
        result.Parameter.Should().Be(expectedParameter);
    }
}
