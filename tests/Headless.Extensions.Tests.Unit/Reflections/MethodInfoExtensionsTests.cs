using System.Reflection;

namespace Tests.Reflections;

public sealed class MethodInfoExtensionsTests
{
    [Fact]
    public void should_return_true_for_async_methods_when_is_async()
    {
        _ReadMethodInfo(nameof(TestClass.TaskMethod)).IsAsync().Should().BeTrue();
        _ReadMethodInfo(nameof(TestClass.ValueTaskMethod)).IsAsync().Should().BeTrue();
        _ReadMethodInfo(nameof(TestClass.TaskOfTMethod)).IsAsync().Should().BeTrue();
        _ReadMethodInfo(nameof(TestClass.ValueTaskOfTMethod)).IsAsync().Should().BeTrue();
        _ReadMethodInfo(nameof(TestClass.AsyncTaskMethod)).IsAsync().Should().BeTrue();
        _ReadMethodInfo(nameof(TestClass.AsyncValueTaskMethod)).IsAsync().Should().BeTrue();
        _ReadMethodInfo(nameof(TestClass.IAsyncEnumeratorMethod)).IsAsync().Should().BeTrue();
        _ReadMethodInfo(nameof(TestClass.IAsyncEnumerableMethod)).IsAsync().Should().BeTrue();
        _ReadMethodInfo(nameof(TestClass.AsyncVoidMethod)).IsAsync().Should().BeTrue();
    }

    [Fact]
    public void should_return_false_for_non_async_methods_when_is_async()
    {
        _ReadMethodInfo(nameof(TestClass.NonAsyncMethod)).IsAsync().Should().BeFalse();
        _ReadMethodInfo(nameof(TestClass.NonAsyncGenericMethod)).IsAsync().Should().BeFalse();
    }

    private static MethodInfo _ReadMethodInfo(string methodName)
    {
        return typeof(TestClass).GetMethod(
            methodName,
            BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly,
            null,
            Type.EmptyTypes,
            null
        )!;
    }

    private static class TestClass
    {
        public static void NonAsyncMethod() { }

        public static List<int> NonAsyncGenericMethod()
        {
            return [0];
        }

        public static Task<int> TaskOfTMethod()
        {
            return Task.FromResult(0);
        }

        public static ValueTask<int> ValueTaskOfTMethod()
        {
            return ValueTask.FromResult(0);
        }

        // ReSharper disable once AsyncVoidMethod
#pragma warning disable VSTHRD100 // Intentional async-void test data for reflection tests.
        public static async void AsyncVoidMethod()
        {
            await Task.Yield();
        }
#pragma warning restore VSTHRD100

        public static async Task AsyncTaskMethod()
        {
            await Task.CompletedTask;
        }

        public static Task TaskMethod()
        {
            return Task.CompletedTask;
        }

        public static ValueTask ValueTaskMethod()
        {
            return ValueTask.CompletedTask;
        }

        public static async ValueTask AsyncValueTaskMethod()
        {
            await Task.Yield();
        }

        public static IAsyncEnumerable<int> IAsyncEnumerableMethod()
        {
            return new List<int> { 0 }.ToAsyncEnumerable();
        }

        public static async IAsyncEnumerator<int> IAsyncEnumeratorMethod()
        {
            var result = await Task.FromResult(0);

            yield return result;
        }
    }
}
