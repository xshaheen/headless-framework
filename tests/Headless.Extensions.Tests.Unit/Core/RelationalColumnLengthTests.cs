// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Testing.Tests;

namespace Tests;

public sealed class RelationalColumnLengthTests : TestBase
{
    private const string _Option = "StoreOptions.KeyMaxLength";

    [Fact]
    public void should_name_the_option_and_never_the_value_when_a_value_does_not_fit()
    {
        // when
        var act = () => RelationalColumnLength.EnsureFits("secret-key", 9, _Option);

        // then
        act.Should()
            .Throw<ArgumentException>()
            .WithMessage(
                "A key of 10 characters does not fit its column, which holds 9. Raise `StoreOptions.KeyMaxLength`, and widen the column in a database that already has the table. (Parameter 'value')"
            );
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345678")]
    public void should_accept_a_value_that_fits(string value)
    {
        var act = () => RelationalColumnLength.EnsureFits(value, 8, _Option);

        act.Should().NotThrow();
    }

    [Fact]
    public void should_leave_a_value_to_the_database_when_only_its_code_points_fit()
    {
        // given: eight code points in sixteen UTF-16 units, which PostgreSQL stores in a column of eight
        var value = string.Concat(Enumerable.Repeat("\U0001F600", 8));

        // when
        var act = () => RelationalColumnLength.EnsureFits(value, 8, _Option);

        // then
        value.Should().HaveLength(16);
        act.Should().NotThrow();
    }

    [Fact]
    public void should_refuse_an_argument_that_can_name_no_column()
    {
        // when
        var noValue = () => RelationalColumnLength.EnsureFits(null!, 8, _Option);
        var noLength = () => RelationalColumnLength.EnsureFits("", -1, _Option);
        var noOption = () => RelationalColumnLength.EnsureFits("", 8, " ");

        // then
        noValue.Should().Throw<ArgumentNullException>().WithParameterName("value");
        noLength.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maxLength");
        noOption.Should().Throw<ArgumentException>().WithParameterName("option");
    }
}
