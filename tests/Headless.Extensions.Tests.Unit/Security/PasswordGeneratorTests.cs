// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Security;

namespace Tests.Security;

public sealed class PasswordGeneratorTests
{
    private readonly PasswordGenerator _passwordGenerator = new();

    [Fact]
    public void should_return_password_of_specified_length_when_generate_password()
    {
        // given
        const int length = 12;

        // when
        var password = _passwordGenerator.GeneratePassword(new GeneratePasswordOptions(length));

        // then
        password.Should().HaveLength(length);
    }

    [Fact]
    public void should_contain_required_unique_characters_when_generate_password()
    {
        // given
        const int length = 10;
        const int requiredUniqueChars = 10;

        // when
        var password = _passwordGenerator.GeneratePassword(
            new GeneratePasswordOptions(length) { RequiredUniqueChars = requiredUniqueChars }
        );

        // then
        password.Should().HaveLength(length);
        password.Distinct().Should().HaveCountGreaterThanOrEqualTo(requiredUniqueChars);
    }

    [Fact]
    public void should_throw_if_invalid_configuration_when_generate_password()
    {
        // when
        Action act = () =>
            _passwordGenerator.GeneratePassword(
                new GeneratePasswordOptions(10)
                {
                    UseDigitsInRemaining = false,
                    UseLowercaseInRemaining = false,
                    UseUppercaseInRemaining = false,
                    UseNonAlphanumericInRemaining = false,
                }
            );

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Invalid password configuration provided. At least one character set must be used in remaining characters."
            );
    }

    [Fact]
    public void should_allow_no_remaining_pool_when_generate_password_required_sets_fill_length()
    {
        // when
        var password = _passwordGenerator.GeneratePassword(
            new GeneratePasswordOptions(4)
            {
                UseDigitsInRemaining = false,
                UseLowercaseInRemaining = false,
                UseUppercaseInRemaining = false,
                UseNonAlphanumericInRemaining = false,
            }
        );

        // then
        password.Should().HaveLength(4);
        password.Any(char.IsDigit).Should().BeTrue();
        password.Any(char.IsLower).Should().BeTrue();
        password.Any(char.IsUpper).Should().BeTrue();
        password.AsEnumerable().Should().Contain(c => !char.IsLetterOrDigit(c));
    }

    [Fact]
    public void should_bound_required_unique_chars_by_length_before_requiring_remaining_pool_when_generate_password()
    {
        // when
        var password = _passwordGenerator.GeneratePassword(
            new GeneratePasswordOptions(4)
            {
                RequiredUniqueChars = 5,
                UseDigitsInRemaining = false,
                UseLowercaseInRemaining = false,
                UseUppercaseInRemaining = false,
                UseNonAlphanumericInRemaining = false,
            }
        );

        // then
        password.Should().HaveLength(4);
        password.Distinct().Should().HaveCount(4);
    }

    [Fact]
    public void should_throw_invalid_operation_exception_when_validate_required_unique_chars()
    {
        // when
        Action action = () =>
            _passwordGenerator.GeneratePassword(new GeneratePasswordOptions(12) { RequiredUniqueChars = 200 });

        // then
        action
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Invalid password configuration provided. Required unique characters count is greater than the total available characters."
            );
    }

    [Fact]
    public void should_throw_argument_out_of_range_exception_when_generate_password()
    {
        // given
        const int length = -1;

        // when
        Action action = () => _passwordGenerator.GeneratePassword(new GeneratePasswordOptions(length));

        // then
        action.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_throw_when_generate_password_length_is_smaller_than_required_character_sets()
    {
        // when (defaults require digit + lowercase + uppercase + non-alphanumeric => 4 required sets)
        Action action = () => _passwordGenerator.GeneratePassword(new GeneratePasswordOptions(2));

        // then
        action.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void should_return_exactly_the_requested_length_when_generate_password()
    {
        // when
        var password = _passwordGenerator.GeneratePassword(new GeneratePasswordOptions(6));

        // then
        password.Should().HaveLength(6);
    }

    [Fact]
    public void should_not_crash_when_generate_password_required_unique_chars_exceed_enabled_remaining_set()
    {
        // when (only digits are enabled for the "remaining" pool, so fewer than 20 distinct chars exist)
        Action action = () =>
            _passwordGenerator.GeneratePassword(new GeneratePasswordOptions(20) { RequiredUniqueChars = 20 });

        // then
        action.Should().NotThrow();
    }

    [Fact]
    public void should_contain_each_required_character_set_when_generate_password_with_defaults()
    {
        // given — defaults require a digit, lowercase, uppercase, and non-alphanumeric character
        var password = _passwordGenerator.GeneratePassword(new GeneratePasswordOptions(16));

        // then
        password.Should().HaveLength(16);
        password.Any(char.IsDigit).Should().BeTrue("a digit is required by default");
        password.Any(char.IsLower).Should().BeTrue("a lowercase letter is required by default");
        password.Any(char.IsUpper).Should().BeTrue("an uppercase letter is required by default");
        password
            .AsEnumerable()
            .Should()
            .Contain(c => !char.IsLetterOrDigit(c), "a non-alphanumeric is required by default");
    }

    [Fact]
    public void should_throw_when_generate_password_required_unique_chars_is_negative()
    {
        var act = () =>
            _passwordGenerator.GeneratePassword(new GeneratePasswordOptions(12) { RequiredUniqueChars = -1 });

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    public void should_count_only_the_enabled_required_sets_against_the_length_when_generate_password(
        bool digit,
        bool lowercase,
        bool uppercase,
        bool nonAlphanumeric
    )
    {
        // when - three required sets fit a password of three characters
        var password = _passwordGenerator.GeneratePassword(
            new GeneratePasswordOptions(3)
            {
                RequireDigit = digit,
                RequireLowercase = lowercase,
                RequireUppercase = uppercase,
                RequireNonAlphanumeric = nonAlphanumeric,
            }
        );

        // then
        password.Should().HaveLength(3);
        password.Any(char.IsAsciiDigit).Should().Be(digit);
        password.Any(char.IsAsciiLetterLower).Should().Be(lowercase);
        password.Any(char.IsAsciiLetterUpper).Should().Be(uppercase);
        password.Any(c => !char.IsAsciiLetterOrDigit(c)).Should().Be(nonAlphanumeric);
    }

    [Theory]
    [InlineData(true, false, false, false, "0123456789")]
    [InlineData(false, true, false, false, "abcdefghijklmnopqrstuvwxyz")]
    [InlineData(false, false, true, false, "ABCDEFGHIJKLMNOPQRSTUVWXYZ")]
    [InlineData(false, false, false, true, "!@#$%^&*+=")]
    public void should_fill_the_password_only_from_the_enabled_remaining_sets_when_generate_password(
        bool digits,
        bool lowercase,
        bool uppercase,
        bool nonAlphanumeric,
        string allowed
    )
    {
        // when
        var password = _passwordGenerator.GeneratePassword(
            new GeneratePasswordOptions(200)
            {
                RequireDigit = false,
                RequireLowercase = false,
                RequireUppercase = false,
                RequireNonAlphanumeric = false,
                UseDigitsInRemaining = digits,
                UseLowercaseInRemaining = lowercase,
                UseUppercaseInRemaining = uppercase,
                UseNonAlphanumericInRemaining = nonAlphanumeric,
            }
        );

        // then
        password.Should().HaveLength(200);
        password.Except(allowed).Should().BeEmpty();
    }

    [Fact]
    public void should_use_every_available_character_once_when_generate_password_requires_all_of_them()
    {
        // given - 10 digits, 26 lowercase, 26 uppercase, and 10 symbols
        const int available = 72;

        // when
        var password = generate(available);
        var tooMany = () => generate(available + 1);

        // then
        password.Should().HaveLength(available);
        password.Distinct().Should().HaveCount(available);
        tooMany.Should().Throw<InvalidOperationException>();

        string generate(int length)
        {
            return _passwordGenerator.GeneratePassword(
                new GeneratePasswordOptions(length)
                {
                    RequiredUniqueChars = length,
                    UseDigitsInRemaining = true,
                    UseLowercaseInRemaining = true,
                    UseUppercaseInRemaining = true,
                    UseNonAlphanumericInRemaining = true,
                }
            );
        }
    }

    [Fact]
    public void should_not_put_the_required_sets_in_a_fixed_order_when_generate_password()
    {
        // when - unshuffled, the first of four required characters is always the digit
        var firstCharacters = Enumerable
            .Range(0, 100)
            .Select(_ => _passwordGenerator.GeneratePassword(new GeneratePasswordOptions(4))[0]);

        // then
        firstCharacters.Should().Contain(c => !char.IsAsciiDigit(c));
    }
}
