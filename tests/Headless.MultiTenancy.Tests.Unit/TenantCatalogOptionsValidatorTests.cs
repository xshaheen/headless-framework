// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using FluentValidation.TestHelper;
using Headless;
using Headless.MultiTenancy;

namespace Tests;

public sealed class TenantCatalogOptionsValidatorTests
{
    private readonly TenantCatalogOptionsValidator _sut = new();

    [Fact]
    public void should_accept_default_options()
    {
        // given
        var options = new TenantCatalogOptions();

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void should_default_to_a_non_backtracking_identifier_pattern_without_a_match_timeout()
    {
        // when
        var pattern = new TenantCatalogOptions().IdentifierPattern;

        // then — a wall-clock timeout would reject a valid identifier on a busy machine
        pattern.Options.Should().HaveFlag(RegexOptions.NonBacktracking);
        pattern.MatchTimeout.Should().Be(Regex.InfiniteMatchTimeout);
    }

    [Theory]
    [InlineData("acme", true)]
    [InlineData("acme-corp-2", true)]
    [InlineData("123", true)]
    [InlineData("a", true)]
    [InlineData("", false)]
    [InlineData("-", false)]
    [InlineData("-acme", false)]
    [InlineData("acme-", false)]
    [InlineData("acme--corp", false)]
    [InlineData("acme\n", false)]
    [InlineData("\nacme", false)]
    [InlineData("Acme", false)]
    [InlineData("acme.com", false)]
    [InlineData("acme_corp", false)]
    [InlineData("acme corp", false)]
    [InlineData("\u00e9cole", false)]
    [InlineData("\u0661", false)]
    public void should_accept_the_same_identifiers_as_the_shared_slug_pattern(string identifier, bool expected)
    {
        // when
        var actual = new TenantCatalogOptions().IdentifierPattern.IsMatch(identifier);

        // then
        actual.Should().Be(expected);
        RegexPatterns.Slug.IsMatch(identifier).Should().Be(expected);
    }

    [Fact]
    public void should_reject_a_backtracking_identifier_pattern_without_a_match_timeout()
    {
        // given
        var options = new TenantCatalogOptions
        {
            IdentifierPattern = new Regex("^[a-z]+\\z", RegexOptions.None, Regex.InfiniteMatchTimeout),
        };

        // when
        var result = _sut.TestValidate(options);

        // then — the message names both ways out
        result
            .ShouldHaveValidationErrorFor(x => x.IdentifierPattern)
            .Should()
            .ContainSingle(failure =>
                failure.ErrorMessage.Contains("match timeout", StringComparison.Ordinal)
                && failure.ErrorMessage.Contains("NonBacktracking", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_accept_a_non_backtracking_identifier_pattern_without_a_match_timeout()
    {
        // given
        var options = new TenantCatalogOptions
        {
            IdentifierPattern = new Regex("^[a-z]+\\z", RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout),
        };

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_non_positive_cache_expiration(int seconds)
    {
        // given
        var options = new TenantCatalogOptions { CacheExpiration = TimeSpan.FromSeconds(seconds) };

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.CacheExpiration);
    }

    [Fact]
    public void should_reject_negative_unknown_identifier_cache_expiration()
    {
        // given
        var options = new TenantCatalogOptions { UnknownIdentifierCacheExpiration = TimeSpan.FromSeconds(-1) };

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.UnknownIdentifierCacheExpiration);
    }

    [Fact]
    public void should_accept_zero_unknown_identifier_cache_expiration()
    {
        // given — zero disables negative caching; it must not fail validation.
        var options = new TenantCatalogOptions { UnknownIdentifierCacheExpiration = TimeSpan.Zero };

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldNotHaveValidationErrorFor(x => x.UnknownIdentifierCacheExpiration);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(253)]
    public void should_accept_max_identifier_length_up_to_the_hostname_limit(int length)
    {
        // given
        var options = new TenantCatalogOptions { MaxIdentifierLength = length };

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldNotHaveValidationErrorFor(x => x.MaxIdentifierLength);
    }

    [Theory]
    [InlineData(254)]
    [InlineData(int.MaxValue)]
    public void should_reject_max_identifier_length_above_the_hostname_limit(int length)
    {
        // given
        var options = new TenantCatalogOptions { MaxIdentifierLength = length };

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.MaxIdentifierLength);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_zero_or_negative_max_identifier_length(int length)
    {
        // given
        var options = new TenantCatalogOptions { MaxIdentifierLength = length };

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.MaxIdentifierLength);
    }

    [Fact]
    public void should_reject_null_identifier_pattern()
    {
        // given
        var options = new TenantCatalogOptions { IdentifierPattern = null! };

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.IdentifierPattern);
    }

    [Fact]
    public void should_reject_blank_ignored_identifier_entries()
    {
        // given
        var options = new TenantCatalogOptions { IgnoredIdentifiers = ["www", " ", "api"] };

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor("IgnoredIdentifiers[1]");
    }

    [Fact]
    public void should_reject_null_ignored_identifiers_collection()
    {
        // given
        var options = new TenantCatalogOptions { IgnoredIdentifiers = null! };

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.IgnoredIdentifiers);
    }
}
