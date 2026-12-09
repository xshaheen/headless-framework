// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests.Helpers;

public sealed class RecordingLoggerProviderTests : TestBase
{
    [Fact]
    public void should_record_structured_properties_original_format_exception_and_rendered_text()
    {
        using var provider = new RecordingLoggerProvider();
        using var factory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(provider);
        });
        var logger = factory.CreateLogger("MyApp.Orders");
        var error = new InvalidOperationException("payment declined");

        logger.Log(
            LogLevel.Error,
            new EventId(42, "OrderFailed"),
            new KeyValuePair<string, object?>[]
            {
                new("OrderId", 99),
                new("Customer", "alice"),
                new("{OriginalFormat}", "Order {OrderId} failed for {Customer}"),
            },
            error,
            static (_, _) => "Order 99 failed for alice"
        );

        var entry = provider.Entries.Should().ContainSingle().Which;
        entry.Category.Should().Be("MyApp.Orders");
        entry.Level.Should().Be(LogLevel.Error);
        entry.EventId.Should().Be(new EventId(42, "OrderFailed"));
        entry.Message.Should().Be("Order 99 failed for alice");
        entry.OriginalFormat.Should().Be("Order {OrderId} failed for {Customer}");
        entry.Properties.Should().Equal([new("OrderId", 99), new("Customer", "alice")]);
        entry["OrderId"].Should().Be(99);
        entry["Customer"].Should().Be("alice");
        entry["Missing"].Should().BeNull();
        entry.Exception.Should().BeSameAs(error);
        entry
            .Rendered.Should()
            .Contain("Order 99 failed for alice")
            .And.Contain("OrderId=99")
            .And.Contain("Customer=alice")
            .And.Contain("payment declined");
    }

    [Fact]
    public async Task should_complete_the_wait_when_a_matching_entry_is_logged_after_it_starts()
    {
        // given
        using var provider = new RecordingLoggerProvider();
        var logger = provider.CreateLogger("MyApp.Orders");
        var wait = provider.WaitForEntryAsync(
            entry => entry.Message.Contains("shipped", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            AbortToken
        );

        // when
        logger.LogInformation("Order 7 created");
        var pendingAfterOtherEntry = wait.IsCompleted;
        logger.LogInformation("Order 7 shipped");

        // then
        pendingAfterOtherEntry.Should().BeFalse();
        var entry = await wait.Bounded();
        entry.Message.Should().Be("Order 7 shipped");
    }

    [Fact]
    public async Task should_complete_the_wait_at_once_when_a_matching_entry_already_exists()
    {
        // given
        using var provider = new RecordingLoggerProvider();
        provider.CreateLogger("MyApp.Orders").LogWarning("Order 7 shipped late");

        // when
        var wait = provider.WaitForEntryAsync(entry => entry.Level == LogLevel.Warning, TimeSpan.Zero, AbortToken);

        // then
        wait.IsCompletedSuccessfully.Should().BeTrue();
        (await wait).Message.Should().Be("Order 7 shipped late");
    }

    [Fact]
    public async Task should_throw_timeout_exception_when_no_entry_matches_within_the_budget()
    {
        // given
        using var provider = new RecordingLoggerProvider();
        provider.CreateLogger("MyApp.Orders").LogInformation("Order 7 created");

        // when
        var act = () =>
            provider.WaitForEntryAsync(
                entry => entry.Level == LogLevel.Error,
                TimeSpan.FromMilliseconds(50), // real-wait: the budget runs on real time, and its expiry is the behavior under test
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<TimeoutException>().WithMessage("*1 recorded entr*");
    }

    [Fact]
    public async Task should_cancel_the_wait_when_the_token_is_cancelled()
    {
        // given
        using var provider = new RecordingLoggerProvider();
        using var cts = new CancellationTokenSource();
        var wait = provider.WaitForEntryAsync(_ => true, Timeout.InfiniteTimeSpan, cts.Token);

        // when
        await cts.CancelAsync();

        // then
        await wait.Awaiting(w => w).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_fault_the_wait_without_failing_the_logger_when_the_predicate_throws()
    {
        // given
        using var provider = new RecordingLoggerProvider();
        var logger = provider.CreateLogger("MyApp.Orders");
        var wait = provider.WaitForEntryAsync(
            _ => throw new InvalidOperationException("bad predicate"),
            TimeSpan.FromSeconds(30),
            AbortToken
        );

        // when
        var log = () => logger.LogInformation("Order 7 created");

        // then
        log.Should().NotThrow();
        provider.Entries.Should().ContainSingle();
        await wait.Awaiting(w => w)
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("bad predicate");
    }

    [Fact]
    public void should_filter_by_dot_delimited_category_prefix_and_min_level()
    {
        using var provider = new RecordingLoggerProvider("Tests.Probes", LogLevel.Warning);
        var exact = provider.CreateLogger("Tests.Probes");
        var child = provider.CreateLogger("Tests.Probes.Jobs");
        var sibling = provider.CreateLogger("Tests.ProbesExtra");

        exact.LogInformation("below min level");
        exact.LogWarning("exact match");
        child.LogError("child match");
        sibling.LogError("sibling should be ignored");
        exact.Log(LogLevel.None, new EventId(1), "none", null, static (s, _) => s);

        provider.Entries.Should().HaveCount(2);
        provider.Entries.Select(static e => e.Category).Should().Equal("Tests.Probes", "Tests.Probes.Jobs");
        provider.Entries.Select(static e => e.Message).Should().Equal("exact match", "child match");
    }

    [Fact]
    public async Task should_capture_nested_async_local_scopes_across_categories_and_isolate_concurrent_tasks()
    {
        using var provider = new RecordingLoggerProvider("Tests.Probes");
        var appLogger = provider.CreateLogger("MyApp.Middleware");
        var probeLogger = provider.CreateLogger("Tests.Probes");

        using (
            appLogger.BeginScope(
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["TenantId"] = "tenant-a",
                    ["Step"] = "outer",
                }
            )
        )
        {
            using (
                appLogger.BeginScope(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["Step"] = "inner",
                        ["CorrelationId"] = "corr-1",
                        ["{OriginalFormat}"] = "ignored",
                    }
                )
            )
            {
                await Task.Yield();
                probeLogger.LogInformation("inside nested scope");
            }

            probeLogger.LogInformation("after inner scope disposed");
        }

        probeLogger.LogInformation("outside scopes");

        provider.Entries.Should().HaveCount(3);

        var nested = provider.Entries[0];
        nested.Scope("TenantId").Should().Be("tenant-a");
        nested.Scope("Step").Should().Be("inner");
        nested.Scope("CorrelationId").Should().Be("corr-1");
        nested.Scope("{OriginalFormat}").Should().BeNull();
        nested.Scope("Missing").Should().BeNull();

        var outer = provider.Entries[1];
        outer.Scope("TenantId").Should().Be("tenant-a");
        outer.Scope("Step").Should().Be("outer");
        outer.Scope("CorrelationId").Should().BeNull();

        provider.Entries[2].Scopes.Should().BeEmpty();
    }

    [Fact]
    public void should_keep_recording_across_multiple_factories_when_one_factory_disposes()
    {
        using var shared = new RecordingLoggerProvider();

        using (
            var first = Microsoft.Extensions.Logging.LoggerFactory.Create(b =>
            {
                b.SetMinimumLevel(LogLevel.Trace);
                b.AddProvider(shared);
            })
        )
        {
            first.CreateLogger("Host.One").LogInformation("from host one");
        }

        using var second = Microsoft.Extensions.Logging.LoggerFactory.Create(b =>
        {
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddProvider(shared);
        });
        var secondLogger = second.CreateLogger("Host.Two");
        using (secondLogger.BeginScope(new Dictionary<string, object?>(StringComparer.Ordinal) { ["Host"] = "two" }))
        {
            secondLogger.LogInformation("from host two");
        }

        shared.Entries.Should().HaveCount(2);
        shared.Entries[0].Message.Should().Be("from host one");
        shared.Entries[1].Message.Should().Be("from host two");
        shared.Entries[1].Scope("Host").Should().Be("two");

        shared.Clear();
        shared.Entries.Should().BeEmpty();
    }

    [Fact]
    public void should_create_typed_logger_with_cleaned_category_name()
    {
        using var provider = new RecordingLoggerProvider();
        var logger = provider.CreateLogger<List<int>>();
        var nestedLogger = provider.CreateLogger<NestedCategory>();

        logger.LogInformation("generic");
        using (nestedLogger.BeginScope(new Dictionary<string, object?>(StringComparer.Ordinal) { ["K"] = "V" }))
        {
            nestedLogger.LogWarning("nested");
        }

        provider.Entries.Should().HaveCount(2);
        provider.Entries[0].Category.Should().Be("System.Collections.Generic.List");
        provider.Entries[0].Message.Should().Be("generic");
        provider.Entries[1].Category.Should().EndWith(".RecordingLoggerProviderTests.NestedCategory");
        provider.Entries[1].Scope("K").Should().Be("V");
    }

    private sealed class NestedCategory;

    [Fact]
    public void should_reject_invalid_arguments()
    {
        var blankPrefix = () => new RecordingLoggerProvider("  ");
        using var provider = new RecordingLoggerProvider();
        var nullCategory = () => provider.CreateLogger(null!);
        var logger = provider.CreateLogger("Test");
        var nullFormatter = () => logger.Log(LogLevel.Information, default, "state", null, null!);

        blankPrefix.Should().Throw<ArgumentException>().WithParameterName("categoryPrefix");
        nullCategory.Should().Throw<ArgumentNullException>().WithParameterName("categoryName");
        nullFormatter.Should().Throw<ArgumentNullException>().WithParameterName("formatter");
    }
}
