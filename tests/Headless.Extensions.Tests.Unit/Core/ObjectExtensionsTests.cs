namespace Tests.Core;

public sealed class ObjectExtensionsTests
{
    [Fact]
    public void in_tests()
    {
        5.In(1, 3, 5, 7).Should().Be(true);
        6.In(1, 3, 5, 7).Should().Be(false);

        int? number = null;
        number.In(2, 3, 5).Should().Be(false);

        var str = "a";
        str.In("a", "b", "c").Should().Be(true);

        str = null;
        str.In("a", "b", "c").Should().Be(false);
    }

    [Fact]
    public void should_leave_as_to_the_assertion_library_when_a_file_imports_both()
    {
        // This file imports System, the namespace of the Headless extension methods, and AwesomeAssertions. A second
        // As<T>(object) in scope makes the call ambiguous, so the test project stops compiling (CS0121).
        object value = "text";

        value.As<string>().Should().Be("text");
    }

    [Fact]
    public void in_accepts_a_type_that_is_not_equatable()
    {
        // An enum does not implement IEquatable<T>, so this binds to the array overload.
        DayOfWeek.Monday.In(DayOfWeek.Monday, DayOfWeek.Friday).Should().BeTrue();
        DayOfWeek.Sunday.In(DayOfWeek.Monday, DayOfWeek.Friday).Should().BeFalse();
    }
}
