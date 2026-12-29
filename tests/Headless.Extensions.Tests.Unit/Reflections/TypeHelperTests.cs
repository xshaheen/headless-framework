// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Reflection;
using Headless.Reflection;
using Headless.Testing.Tests;

namespace Tests.Reflections;

public sealed class TypeHelperTests : TestBase
{
    public interface IDerivedPlugin;

    public sealed class PublicDerivedPlugin : IDerivedPlugin;

    public class OpenGenericPlugin<T> : IDerivedPlugin;

    private sealed class PrivateNestedPlugin : IDerivedPlugin;

    internal sealed class InternalNestedPlugin : IDerivedPlugin;

    [Fact]
    public void should_work_as_expected_when_get_default_value()
    {
        typeof(bool).GetDefaultValue().Should().Be(false);
        typeof(byte).GetDefaultValue().Should().Be(0);
        typeof(int).GetDefaultValue().Should().Be(0);
        typeof(string).GetDefaultValue().Should().BeNull();
        typeof(void).GetDefaultValue().Should().BeNull();
        typeof(MyEnum).GetDefaultValue().Should().Be(MyEnum.MyValue0);
    }

    [Fact]
    public void should_return_only_visible_closed_concrete_classes_from_get_derived_types()
    {
        // when
        var discovered = TypeHelper.GetDerivedTypes<IDerivedPlugin>([typeof(TypeHelperTests).Assembly]).ToList();

        // then
        discovered.Should().Contain(typeof(PublicDerivedPlugin));
        discovered.Should().NotContain(typeof(PrivateNestedPlugin));
        discovered.Should().NotContain(typeof(InternalNestedPlugin));
        discovered.Should().NotContain(typeof(OpenGenericPlugin<>));
    }

    [Fact]
    public void should_trace_loader_exceptions_and_keep_loadable_types_in_get_derived_types()
    {
        // given
        using var listener = new CapturingTraceListener();
        Trace.Listeners.Add(listener);

        try
        {
            var partialAssembly = new PartialDefinedTypesAssembly(typeof(PublicDerivedPlugin));

            // when
            var discovered = TypeHelper.GetDerivedTypes<IDerivedPlugin>([partialAssembly]).ToList();

            // then
            discovered.Should().ContainSingle().Which.Should().Be<PublicDerivedPlugin>();
            listener.Messages.Should().Contain(m => m.Contains("Missing plugin dependency.", StringComparison.Ordinal));
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    }

    private sealed class PartialDefinedTypesAssembly(Type loadableType) : Assembly
    {
        public override string FullName => "PartialDefinedTypesAssembly, Version=1.0.0.0";

        public override IEnumerable<TypeInfo> DefinedTypes =>
            throw new ReflectionTypeLoadException(
                [loadableType, null],
                [null, new FileNotFoundException("Missing plugin dependency.")]
            );
    }

    private sealed class CapturingTraceListener : TraceListener
    {
        public List<string> Messages { get; } = [];

        public override void Write(string? message)
        {
            if (message is not null)
            {
                Messages.Add(message);
            }
        }

        public override void WriteLine(string? message)
        {
            if (message is not null)
            {
                Messages.Add(message);
            }
        }
    }

    [Theory]
    [InlineData(typeof(byte), true)]
    [InlineData(typeof(int), true)]
    [InlineData(typeof(long), true)]
    [InlineData(typeof(ulong), true)]
    [InlineData(typeof(float), true)]
    [InlineData(typeof(double), true)] // regression: double was previously omitted
    [InlineData(typeof(char), true)] // regression: char was previously omitted
    [InlineData(typeof(decimal), true)]
    [InlineData(typeof(bool), true)]
    [InlineData(typeof(DateTime), true)]
    [InlineData(typeof(DateTimeOffset), true)]
    [InlineData(typeof(TimeSpan), true)]
    [InlineData(typeof(Guid), true)]
    [InlineData(typeof(string), false)]
    [InlineData(typeof(object), false)]
    [InlineData(typeof(int?), false)]
    public void is_non_nullable_primitive_type_should_match_expected(Type type, bool expected)
    {
        TypeHelper.IsNonNullablePrimitiveType(type).Should().Be(expected);
    }

    private enum MyEnum
    {
        MyValue0,
    }
}
