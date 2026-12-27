// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.Threading;

namespace Tests.Threading;

public sealed class AmbientValueTests : TestBase
{
    [Fact]
    public void should_return_default_when_no_scope_is_open()
    {
        new AmbientValue<string>().Current.Should().BeNull();
        new AmbientValue<int?>().Current.Should().BeNull();
    }

    [Fact]
    public void should_expose_the_pushed_value_until_the_scope_is_disposed()
    {
        // given
        var sut = new AmbientValue<string>();

        // when
        var scope = sut.Push("a");

        // then
        sut.Current.Should().Be("a");

        // when
        scope.Dispose();

        // then
        sut.Current.Should().BeNull();
    }

    [Fact]
    public void should_restore_the_outer_value_when_the_inner_scope_is_disposed()
    {
        // given
        var sut = new AmbientValue<string>();
        using var outer = sut.Push("outer");
        var inner = sut.Push("inner");
        sut.Current.Should().Be("inner");

        // when
        inner.Dispose();

        // then
        sut.Current.Should().Be("outer");
    }

    [Fact]
    public void should_hide_the_outer_value_when_default_is_pushed()
    {
        // given
        var sut = new AmbientValue<string>();
        using var outer = sut.Push("outer");

        // when
        using var inner = sut.Push(null);

        // then
        sut.Current.Should().BeNull();
    }

    [Fact]
    public void should_tell_a_pushed_default_from_no_scope_when_the_value_type_is_nullable()
    {
        // given
        var sut = new AmbientValue<int?>();

        // when
        using var scope = sut.Push(0);

        // then
        sut.Current.Should().Be(0);
    }

    [Fact]
    public void should_keep_the_inner_value_and_skip_the_outer_when_the_outer_scope_is_disposed_first()
    {
        // given
        var sut = new AmbientValue<string>();
        var outer = sut.Push("outer");
        var inner = sut.Push("inner");

        // when
        outer.Dispose();

        // then
        sut.Current.Should().Be("inner");

        // when
        inner.Dispose();

        // then the closed outer frame is not restored
        sut.Current.Should().BeNull();
    }

    [Fact]
    public void should_not_throw_or_change_the_value_when_a_scope_is_disposed_twice()
    {
        // given
        var sut = new AmbientValue<string>();
        using var outer = sut.Push("outer");
        var inner = sut.Push("inner");
        inner.Dispose();
        using var next = sut.Push("next");

        // when
        var disposeAgain = () => inner.Dispose();

        // then
        disposeAgain.Should().NotThrow();
        sut.Current.Should().Be("next");
    }

    [Fact]
    public async Task should_flow_the_value_into_a_child_task()
    {
        // given
        var sut = new AmbientValue<string>();
        using var scope = sut.Push("parent");

        // when
        var seen = await Task.Run(() => sut.Current, AbortToken);

        // then
        seen.Should().Be("parent");
    }

    [Fact]
    public async Task should_stop_a_child_flow_that_outlives_the_scope_from_seeing_the_value()
    {
        // given
        var sut = new AmbientValue<string>();
        var scope = sut.Push("parent");
        var childRead = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var child = Task.Run(
            async () =>
            {
                childRead.SetResult(sut.Current);
                await parentDisposed.Task;
                return (Before: await childRead.Task, After: sut.Current);
            },
            AbortToken
        );

        // when
        await childRead.Task;
        scope.Dispose();
        parentDisposed.SetResult();
        var (before, after) = await child;

        // then
        before.Should().Be("parent");
        after.Should().BeNull();
    }

    [Fact]
    public async Task should_keep_the_scope_open_in_the_parent_when_a_child_flow_disposes_its_own_scope()
    {
        // given
        var sut = new AmbientValue<string>();
        using var parent = sut.Push("parent");

        // when
        var childSaw = await Task.Run(
            () =>
            {
                using (sut.Push("child"))
                {
                    return sut.Current;
                }
            },
            AbortToken
        );

        // then
        childSaw.Should().Be("child");
        sut.Current.Should().Be("parent");
    }

    [Fact]
    public async Task should_not_reopen_a_closed_frame_as_the_parent_of_a_scope_pushed_in_a_child_flow()
    {
        // given
        var sut = new AmbientValue<string>();
        using var outer = sut.Push("outer");
        var middle = sut.Push("middle");
        var middleDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var child = Task.Run(
            async () =>
            {
                await middleDisposed.Task;
                var inner = sut.Push("inner");
                inner.Dispose();
                return sut.Current;
            },
            AbortToken
        );

        // when
        middle.Dispose();
        middleDisposed.SetResult();
        var afterInner = await child;

        // then
        afterInner.Should().Be("outer");
    }

    [Fact]
    public void should_keep_separate_instances_independent()
    {
        // given
        var first = new AmbientValue<string>();
        var second = new AmbientValue<string>();

        // when
        using var scope = first.Push("first");

        // then
        second.Current.Should().BeNull();
    }

    [Fact]
    public void should_not_retain_closed_frames_across_overlapping_handoffs()
    {
        // given - repeated overlapping Push/Dispose handoffs where at most one or two scopes are open at a time
        var sut = new AmbientValue<string>();
        var current = sut.Push("0");

        for (var i = 1; i <= 50; i++)
        {
            var next = sut.Push(i.ToString(CultureInfo.InvariantCulture));
            current.Dispose();
            current = next;
        }

        try
        {
            // then - current value is the latest open scope and the internal chain does not retain all 50 closed frames
            sut.Current.Should().Be("50");

            var frameField = typeof(AmbientValue<string>).GetField(
                "_frame",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
            )!;
            var asyncLocal = frameField.GetValue(sut)!;
            var top = asyncLocal.GetType().GetProperty("Value")!.GetValue(asyncLocal);
            var depth = 0;

            while (top is not null)
            {
                depth++;
                top = top.GetType().GetProperty("Parent")!.GetValue(top);
            }

            depth.Should().BeLessThanOrEqualTo(2);
        }
        finally
        {
            current.Dispose();
        }

        sut.Current.Should().BeNull();
    }

    [Fact]
    public void should_not_retain_closed_frames_across_multi_open_sliding_window_handoffs()
    {
        // given - sliding window keeping 2 scopes open at rest while disposing the oldest
        var sut = new AmbientValue<string>();
        var oldest = sut.Push("0");
        var newest = sut.Push("1");

        for (var i = 2; i <= 50; i++)
        {
            var next = sut.Push(i.ToString(CultureInfo.InvariantCulture));
            oldest.Dispose();
            oldest = newest;
            newest = next;
        }

        try
        {
            sut.Current.Should().Be("50");

            var frameField = typeof(AmbientValue<string>).GetField(
                "_frame",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
            )!;
            var asyncLocal = frameField.GetValue(sut)!;
            var top = asyncLocal.GetType().GetProperty("Value")!.GetValue(asyncLocal);
            var depth = 0;

            while (top is not null)
            {
                depth++;
                top = top.GetType().GetProperty("Parent")!.GetValue(top);
            }

            depth.Should().BeLessThanOrEqualTo(3);
        }
        finally
        {
            newest.Dispose();
            oldest.Dispose();
        }

        sut.Current.Should().BeNull();
    }
}
