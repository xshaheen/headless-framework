// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class SwitchableOptionsTests : TestBase
{
    [Fact]
    public void should_expose_initial_value_through_all_options_interfaces()
    {
        var initial = new SampleOptions { MaxRetries = 3, Label = "default" };
        var sut = new SwitchableOptions<SampleOptions>(initial);

        sut.DefaultValue.Should().BeSameAs(initial);
        sut.CurrentValue.Should().BeSameAs(initial);
        sut.Value.Should().BeSameAs(initial);
        sut.Get(Options.DefaultName).Should().BeSameAs(initial);
        sut.Get("named").Should().BeSameAs(initial);
    }

    [Fact]
    public void should_update_value_and_restore_default_on_reset()
    {
        var initial = new SampleOptions { MaxRetries = 1, Label = "initial" };
        var updated = new SampleOptions { MaxRetries = 5, Label = "updated" };
        var assigned = new SampleOptions { MaxRetries = 9, Label = "assigned" };
        var sut = new SwitchableOptions<SampleOptions>(initial);

        sut.Set(updated);
        sut.CurrentValue.Should().BeSameAs(updated);
        sut.Value.Should().BeSameAs(updated);
        sut.Get("any").Should().BeSameAs(updated);

        sut.CurrentValue = assigned;
        sut.CurrentValue.Should().BeSameAs(assigned);

        sut.Reset();
        sut.CurrentValue.Should().BeSameAs(initial);
        sut.DefaultValue.Should().BeSameAs(initial);
    }

    [Fact]
    public void should_scope_value_with_use_and_support_nesting_and_idempotent_dispose()
    {
        var initial = new SampleOptions { MaxRetries = 1, Label = "initial" };
        var outer = new SampleOptions { MaxRetries = 2, Label = "outer" };
        var inner = new SampleOptions { MaxRetries = 3, Label = "inner" };
        var later = new SampleOptions { MaxRetries = 4, Label = "later" };
        var sut = new SwitchableOptions<SampleOptions>(initial);

        var outerScope = sut.Use(outer);
        sut.CurrentValue.Should().BeSameAs(outer);

        using (sut.Use(inner))
        {
            sut.CurrentValue.Should().BeSameAs(inner);
        }

        sut.CurrentValue.Should().BeSameAs(outer);

        outerScope.Dispose();
        sut.CurrentValue.Should().BeSameAs(initial);

        // Disposing the same scope a second time must not overwrite subsequent changes.
        sut.Set(later);
        outerScope.Dispose();
        sut.CurrentValue.Should().BeSameAs(later);
    }

    [Fact]
    public void should_notify_on_change_listeners_and_stop_after_unsubscribe()
    {
        var initial = new SampleOptions { Label = "initial" };
        var first = new SampleOptions { Label = "first" };
        var scoped = new SampleOptions { Label = "scoped" };
        var sut = new SwitchableOptions<SampleOptions>(initial);

        List<(string Label, string? Name)> observed = [];
        var sub = sut.OnChange((value, name) => observed.Add((value.Label, name)));

        sut.Set(first);

        using (sut.Use(scoped))
        {
            // Inside scope
        }

        sut.Reset();

        sub.Dispose();
        sub.Dispose(); // idempotent

        sut.Set(new SampleOptions { Label = "ignored" });

        observed
            .Should()
            .Equal(
                ("first", Options.DefaultName),
                ("scoped", Options.DefaultName),
                ("first", Options.DefaultName),
                ("initial", Options.DefaultName)
            );
    }

    [Fact]
    public void should_allow_listener_to_unsubscribe_and_subscribe_during_notification_without_deadlocking()
    {
        var initial = new SampleOptions { Label = "initial" };
        var next = new SampleOptions { Label = "next" };
        var sut = new SwitchableOptions<SampleOptions>(initial);

        IDisposable? selfSub = null;
        var reentrantCalls = 0;
        selfSub = sut.OnChange(
            (_, _) =>
            {
                selfSub?.Dispose();
                sut.OnChange((_, _) => reentrantCalls++);
            }
        );

        sut.Set(next);
        reentrantCalls.Should().Be(0);

        sut.Set(initial);
        reentrantCalls.Should().Be(1);
    }

    [Fact]
    public void should_restore_previous_value_when_on_change_listener_throws_during_use()
    {
        var initial = new SampleOptions { Label = "initial" };
        var failing = new SampleOptions { Label = "failing" };
        var sut = new SwitchableOptions<SampleOptions>(initial);
        using var _ = sut.OnChange((_, _) => throw new InvalidOperationException("listener boom"));

        var act = () => sut.Use(failing);

        act.Should().ThrowExactly<InvalidOperationException>().WithMessage("listener boom");
        sut.CurrentValue.Should().BeSameAs(initial);
    }

    [Fact]
    public void should_keep_all_listeners_in_sync_when_one_listener_throws_during_use_or_set()
    {
        var initial = new SampleOptions { Label = "initial" };
        var failing = new SampleOptions { Label = "failing" };
        var updated = new SampleOptions { Label = "updated" };
        var sut = new SwitchableOptions<SampleOptions>(initial);

        List<string> firstObserved = [];
        List<string> thirdObserved = [];
        using var sub1 = sut.OnChange((value, _) => firstObserved.Add(value.Label));
        using var sub2 = sut.OnChange(
            (value, _) =>
            {
                if (string.Equals(value.Label, "failing", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("listener-2 boom");
                }
            }
        );
        using var sub3 = sut.OnChange((value, _) => thirdObserved.Add(value.Label));

        var useAct = () => sut.Use(failing);
        useAct.Should().ThrowExactly<InvalidOperationException>().WithMessage("listener-2 boom");

        // CurrentValue rolled back to initial, and listener 1 must have been re-notified with initial.
        sut.CurrentValue.Should().BeSameAs(initial);
        firstObserved.Should().Equal("failing", "initial");
        thirdObserved.Should().Equal("failing", "initial");

        // During Set, if listener 2 throws, listener 3 must still receive the new value.
        firstObserved.Clear();
        thirdObserved.Clear();
        var setAct = () => sut.Set(failing);
        setAct.Should().ThrowExactly<InvalidOperationException>().WithMessage("listener-2 boom");
        firstObserved.Should().Equal("failing");
        thirdObserved.Should().Equal("failing");

        sut.Set(updated);
        sut.CurrentValue.Should().BeSameAs(updated);
    }

    [Fact]
    public void should_restore_initial_value_when_overlapping_use_scopes_are_disposed_out_of_order()
    {
        var initial = new SampleOptions { Label = "initial" };
        var first = new SampleOptions { Label = "first" };
        var second = new SampleOptions { Label = "second" };
        var sut = new SwitchableOptions<SampleOptions>(initial);

        var scope1 = sut.Use(first);
        var scope2 = sut.Use(second);

        // Disposing outer scope1 first must leave inner scope2 active.
        scope1.Dispose();
        sut.CurrentValue.Should().BeSameAs(second);

        // Disposing inner scope2 must restore initial, never resurrect first.
        scope2.Dispose();
        sut.CurrentValue.Should().BeSameAs(initial);
    }

    [Fact]
    public async Task should_be_thread_safe_under_concurrent_reads_and_writes()
    {
        var initial = new SampleOptions { MaxRetries = 0 };
        var sut = new SwitchableOptions<SampleOptions>(initial);
        var values = Enumerable.Range(1, 20).Select(i => new SampleOptions { MaxRetries = i }).ToArray();

        using var cts = new CancellationTokenSource();
        var writers = Enumerable
            .Range(0, 4)
            .Select(worker =>
                Task.Run(
                    () =>
                    {
                        for (var i = 0; i < 200; i++)
                        {
                            var value = values[(worker + i) % values.Length];
                            using (sut.Use(value))
                            {
                                sut.CurrentValue.Should().NotBeNull();
                            }
                        }
                    },
                    AbortToken
                )
            );

        var reader = Task.Run(
            () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    sut.Value.Should().NotBeNull();
                    sut.Get("any").Should().NotBeNull();
                }
            },
            AbortToken
        );

        await Task.WhenAll(writers);
        await cts.CancelAsync();
        await reader;

        sut.CurrentValue.Should().BeSameAs(initial);
        sut.Reset();
        sut.CurrentValue.Should().BeSameAs(initial);
    }

    [Fact]
    public void should_reject_null_arguments()
    {
        var sut = new SwitchableOptions<SampleOptions>(new SampleOptions());

        var nullCtor = () => new SwitchableOptions<SampleOptions>(null!);
        var nullSet = () => sut.Set(null!);
        var nullProp = () => sut.CurrentValue = null!;
        var nullUse = () => sut.Use(null!);
        var nullOnChange = () => sut.OnChange(null!);

        nullCtor.Should().Throw<ArgumentNullException>().WithParameterName("initialValue");
        nullSet.Should().Throw<ArgumentNullException>().WithParameterName("value");
        nullProp.Should().Throw<ArgumentNullException>().WithParameterName("value");
        nullUse.Should().Throw<ArgumentNullException>().WithParameterName("value");
        nullOnChange.Should().Throw<ArgumentNullException>().WithParameterName("listener");
    }

    private sealed class SampleOptions
    {
        public int MaxRetries { get; init; }

        public string Label { get; init; } = string.Empty;
    }
}
