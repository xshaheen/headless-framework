// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests.Reflections;

public sealed class TypeExtensionsTests : TestBase
{
    private class BaseClass;

    private sealed class DerivedGeneric<T> : BaseClass;

    private sealed class Outer<T>
    {
        public sealed class Inner;

        public sealed class InnerGeneric<U>;
    }

    [Fact]
    public void should_match_generic_and_nullable_types_in_is_of_type()
    {
        // closed generic compared with itself, object, and non-generic base
        typeof(List<int>).IsOfType(typeof(List<int>)).Should().BeTrue();
        typeof(List<int>).IsOfType(typeof(object)).Should().BeTrue();
        typeof(DerivedGeneric<string>).IsOfType(typeof(BaseClass)).Should().BeTrue();
        typeof(List<int>).IsOfType(typeof(List<string>)).Should().BeFalse();

        // Nullable<T> compared with itself, inner type, base type, and unrelated type
        typeof(int?).IsOfType(typeof(int?)).Should().BeTrue();
        typeof(int?).IsOfType(typeof(int)).Should().BeTrue();
        typeof(int?).IsOfType(typeof(ValueType)).Should().BeTrue();
        typeof(Nullable<>).IsOfType(typeof(Nullable<>)).Should().BeTrue();
        typeof(int?).IsOfType(typeof(string)).Should().BeFalse();
    }

    [Fact]
    public void should_reject_open_generic_tasks_in_is_task_of_t_and_unwrap_task()
    {
        typeof(Task<>).IsTaskOfT().Should().BeFalse();
        typeof(ValueTask<>).IsValueTaskOfT().Should().BeFalse();
        typeof(Task<>).UnwrapTask().Should().Be(typeof(Task<>));

        typeof(Task<int>).IsTaskOfT().Should().BeTrue();
        typeof(ValueTask<string>).IsValueTaskOfT().Should().BeTrue();
        typeof(Task<int>).UnwrapTask().Should().Be<int>();
        typeof(Task).UnwrapTask().Should().Be(typeof(void));
    }

    [Fact]
    public void should_return_false_from_is_instantiable_for_uninstantiable_types()
    {
        var genericParam = typeof(List<>).GetGenericArguments()[0];
        var partiallyOpen = typeof(Dictionary<,>).MakeGenericType(typeof(string), genericParam);

        genericParam.IsInstantiable().Should().BeFalse();
        partiallyOpen.IsInstantiable().Should().BeFalse();
        typeof(void).IsInstantiable().Should().BeFalse();
        typeof(int).MakePointerType().IsInstantiable().Should().BeFalse();
        typeof(int).MakeByRefType().IsInstantiable().Should().BeFalse();

        typeof(List<int>).IsInstantiable().Should().BeTrue();
        typeof(int).IsInstantiable().Should().BeTrue();
    }

    [Fact]
    public void should_format_nested_generic_types_and_generic_arrays_in_get_friendly_type_name()
    {
        typeof(Outer<int>.Inner).GetFriendlyTypeName().Should().Be("TypeExtensionsTests.Outer<Int32>.Inner");
        typeof(Outer<int>.InnerGeneric<string>)
            .GetFriendlyTypeName()
            .Should()
            .Be("TypeExtensionsTests.Outer<Int32>.InnerGeneric<String>");
        typeof(List<int>[]).GetFriendlyTypeName().Should().Be("List<Int32>[]");
        typeof(List<int>[,]).GetFriendlyTypeName().Should().Be("List<Int32>[,]");
        typeof(Outer<int>.Inner[]).GetFriendlyTypeName().Should().Be("TypeExtensionsTests.Outer<Int32>.Inner[]");
        typeof(List<int>).GetFriendlyTypeName().Should().Be("List<Int32>");
    }
}
