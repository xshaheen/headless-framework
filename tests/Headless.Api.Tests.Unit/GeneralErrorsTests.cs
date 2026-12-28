// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>What a call to a generated catalog costs, and what the callers that share its instance can rely on.</summary>
public sealed class GeneralErrorsTests : TestBase
{
    private const int _Calls = 1_000;

    [Theory]
    [InlineData("en")]
    [InlineData("ar")]
    [InlineData("ar-EG")]
    public void should_allocate_nothing_when_an_error_without_parameters_is_returned(string culture)
    {
        var uiCulture = CultureInfo.GetCultureInfo(culture);

        // The first call of each culture creates its instance, and the first conversion loads the types.
        _ = _CountFailures(uiCulture, calls: 1);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var failures = _CountFailures(uiCulture, _Calls);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        failures.Should().Be(2 * _Calls);
        allocated.Should().Be(0);
    }

    [Fact]
    public void should_allocate_only_the_error_and_its_text_when_an_error_has_a_parameter()
    {
        var culture = CultureInfo.InvariantCulture;
        _ = GeneralErrors.InvalidParameterValue("limit", culture, culture);
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < _Calls; i++)
        {
            _ = GeneralErrors.InvalidParameterValue("limit", culture, culture);
        }

        var allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / _Calls;

        // The record, its message, and its params. The number is a ceiling, so a cheaper bag does not break the test.
        allocated.Should().BeInRange(1, 512);
    }

    [Fact]
    public void should_share_one_instance_per_culture()
    {
        var english = GeneralErrors.UniqueViolation(CultureInfo.GetCultureInfo("en"));
        var arabic = GeneralErrors.UniqueViolation(CultureInfo.GetCultureInfo("ar"));

        GeneralErrors.UniqueViolation(CultureInfo.GetCultureInfo("en")).Should().BeSameAs(english);
        GeneralErrors.UniqueViolation(CultureInfo.GetCultureInfo("ar")).Should().BeSameAs(arabic);
        arabic.Code.Should().Be(english.Code);
        arabic.Message.Should().NotBe(english.Message);
    }

    [Fact]
    public void should_give_each_throw_its_own_exception_when_the_shared_instance_is_thrown_twice()
    {
        var first = throwShared();
        var second = throwShared();

        second.Should().NotBeSameAs(first);
        second.Error.Should().BeSameAs(first.Error).And.BeSameAs(GeneralErrors.UniqueViolation());

        static ConflictException throwShared()
        {
            var act = () =>
            {
                throw GeneralErrors.UniqueViolation();
            };

            return act.Should().ThrowExactly<ConflictException>().Which;
        }
    }

    private static int _CountFailures(CultureInfo uiCulture, int calls)
    {
        var failures = 0;

        for (var i = 0; i < calls; i++)
        {
            Result plain = GeneralErrors.UniqueViolation(uiCulture);
            Result<string> withValue = GeneralErrors.UniqueViolation(uiCulture);

            failures += plain.TryGetError(out _) ? 1 : 0;
            failures += withValue.IsSuccess ? 0 : 1;
        }

        return failures;
    }
}
