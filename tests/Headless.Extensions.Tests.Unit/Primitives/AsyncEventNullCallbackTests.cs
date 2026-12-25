// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests.Primitives;

public sealed class AsyncEventNullCallbackTests : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_reject_a_null_asynchronous_callback(bool declaresOnlyOriginalOverloads)
    {
        // given
        IAsyncEvent<AsyncEventTests.TestEventArgs> asyncEvent = declaresOnlyOriginalOverloads
            ? new AsyncEventTests.MinimalAsyncEvent()
            : new AsyncEvent<AsyncEventTests.TestEventArgs>();

        // when
        var addValueTask = () => asyncEvent.AddHandler((Func<AsyncEventTests.TestEventArgs, ValueTask>)null!);
        var addTask = () => asyncEvent.AddHandler((Func<AsyncEventTests.TestEventArgs, Task?>)null!);
        var addValueTaskWithResult = () =>
            asyncEvent.AddHandler((Func<AsyncEventTests.TestEventArgs, ValueTask<bool>>)null!);

        // then
        addValueTask.Should().Throw<ArgumentNullException>().WithParameterName("callback");
        addTask.Should().Throw<ArgumentNullException>().WithParameterName("callback");
        addValueTaskWithResult.Should().Throw<ArgumentNullException>().WithParameterName("callback");
        asyncEvent.HasHandlers.Should().BeFalse();
    }
}
