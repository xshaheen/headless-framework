// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Testing.Retry;
using Xunit.Sdk;
using Xunit.v3;

namespace Tests;

public sealed class RetryAttributeTests
{
    private static readonly ConcurrentDictionary<string, int> _Attempts = new(StringComparer.Ordinal);

    // test-timeout: this test exercises the retry attribute itself
    [RetryFact(MaxRetries = 2)]
    public void should_retry_fact_until_it_succeeds()
    {
        _AssertAttempt("fact", expectedSuccessfulAttempt: 2);
    }

    // test-timeout: this test exercises the retry attribute itself
    [RetryFact(MaxRetries = 0)]
    public void should_use_three_attempts_when_max_retries_is_less_than_one()
    {
        _AssertAttempt("fallback", expectedSuccessfulAttempt: 3);
    }

    // test-timeout: this test exercises the retry attribute itself
    [RetryTheory(MaxRetries = 2)]
    [InlineData("first-row")]
    [InlineData("second-row")]
    public void should_retry_each_theory_row_independently(string row)
    {
        _AssertAttempt(row, expectedSuccessfulAttempt: 2);
    }

    // test-timeout: this test exercises the retry attribute itself
    [RetryTheory(MaxRetries = 2, DisableDiscoveryEnumeration = true)]
    [InlineData("delayed-row")]
    public void should_retry_delay_enumerated_theory_rows(string row)
    {
        _AssertAttempt(row, expectedSuccessfulAttempt: 2);
    }

    [Fact]
    public async Task should_round_trip_retry_test_case_serialization()
    {
        await using var testCase = new RetryTestCase(
            4,
            _CreateTestMethod(nameof(should_retry_fact_until_it_succeeds)),
            "display-name",
            "test-case-id",
            @explicit: false,
            testLabel: "row-label",
            disableParallelization: true
        );

        testCase.TestLabel.Should().Be("row-label");

        var serialized = SerializationHelper.Instance.Serialize(testCase);
        var deserialized = SerializationHelper
            .Instance.Deserialize(serialized)
            .Should()
            .BeOfType<RetryTestCase>()
            .Subject;

        deserialized.MaxRetries.Should().Be(4);
        deserialized.DisableParallelization.Should().BeTrue();
    }

    [Fact]
    public async Task should_round_trip_delay_enumerated_retry_test_case_serialization()
    {
        await using var testCase = new RetryDelayEnumeratedTestCase(
            5,
            _CreateTestMethod(nameof(should_retry_delay_enumerated_theory_rows)),
            "display-name",
            "test-case-id",
            @explicit: false,
            skipTestWithoutData: true
        );

        var serialized = SerializationHelper.Instance.Serialize(testCase);
        var deserialized = SerializationHelper
            .Instance.Deserialize(serialized)
            .Should()
            .BeOfType<RetryDelayEnumeratedTestCase>()
            .Subject;

        deserialized.MaxRetries.Should().Be(5);
        deserialized.SkipTestWithoutData.Should().BeTrue();
    }

    [Fact]
    public void should_dispose_delayed_message_bus_idempotently_and_safely_under_late_messages()
    {
        var delivered = new List<IMessageSinkMessage>();
        var inner = Substitute.For<IMessageBus>();
        inner
            .QueueMessage(Arg.Any<IMessageSinkMessage>())
            .Returns(call =>
            {
                delivered.Add(call.Arg<IMessageSinkMessage>());
                return true;
            });

        var msg1 = Substitute.For<IMessageSinkMessage>();
        var msg2 = Substitute.For<IMessageSinkMessage>();
        var late = Substitute.For<IMessageSinkMessage>();
        using var bus = new DelayedMessageBus(inner);
        bus.QueueMessage(msg1);
        bus.QueueMessage(msg2);

        // Simulate a late message arriving while Dispose flushes to innerBus.
        inner.When(b => b.QueueMessage(msg1)).Do(_ => bus.QueueMessage(late));

        bus.Dispose();
        bus.Dispose();

        delivered.Should().Equal(msg1, msg2);
    }

    [Fact]
    public void should_propagate_inner_bus_cancellation_signal_on_dispose()
    {
        var inner = Substitute.For<IMessageBus>();
        inner.QueueMessage(Arg.Any<IMessageSinkMessage>()).Returns(false);
        using var cts = new CancellationTokenSource();
        using var bus = new DelayedMessageBus(inner, cts);
        bus.QueueMessage(Substitute.For<IMessageSinkMessage>());

        bus.Dispose();

        cts.IsCancellationRequested.Should().BeTrue();
        bus.QueueMessage(Substitute.For<IMessageSinkMessage>()).Should().BeFalse();
    }

    [Fact]
    public async Task should_stop_retrying_immediately_when_cancelled_and_preserve_context_aggregator_exceptions()
    {
        // Case 1: cancelling CTS during attempt 1 must not retry and must preserve attempt 1's failure.
        var cancellationAttempts = 0;
        using var cts = new CancellationTokenSource();
        await using var cancelTestCase = _CreateSingleMethodTestCase(typeof(_RunnerProbe), maxRetries: 3);
        await using var scheduler = ExecutionScheduler.CreateUnlimited();

        var innerBus = Substitute.For<IMessageBus>();
        innerBus.QueueMessage(Arg.Any<IMessageSinkMessage>()).Returns(true);

        var cancelSummary = await RetryTestCaseRunner.Instance.Run(
            maxRetries: 3,
            cancelTestCase,
            innerBus,
            new ExceptionAggregator(),
            cts,
            "cancel-test",
            skipReason: null,
            ExplicitOption.Off,
            [
                new Action(() =>
                {
                    cancellationAttempts++;
                    cts.Cancel();
                    throw new InvalidOperationException("cancelled-attempt-failure");
                }),
            ],
            ParallelMode.None,
            scheduler,
            new FixtureMappingManager("Test")
        );

        cancellationAttempts.Should().Be(1);
        cancelSummary.Failed.Should().Be(1);

        // Case 2: an exception present in ctx.Aggregator must not be erased between retries.
        var setupAttempts = 0;
        var aggregator = new ExceptionAggregator();
        await using var setupTestCase = _CreateSingleMethodTestCase(typeof(_RunnerProbe), maxRetries: 2);
        using var setupCts = new CancellationTokenSource();

        var setupSummary = await RetryTestCaseRunner.Instance.Run(
            maxRetries: 2,
            setupTestCase,
            innerBus,
            aggregator,
            setupCts,
            "setup-error-test",
            skipReason: null,
            ExplicitOption.Off,
            [
                new Action(() =>
                {
                    if (++setupAttempts == 1)
                    {
                        aggregator.Add(new InvalidOperationException("case-setup-error"));
                        throw new InvalidOperationException("attempt-1-error");
                    }
                }),
            ],
            ParallelMode.None,
            scheduler,
            new FixtureMappingManager("Test")
        );

        // Attempt 2 receives the preserved ctx.Aggregator exception, so xUnit fails without running the test body again.
        setupAttempts.Should().Be(1);
        setupSummary.Failed.Should().Be(1);
    }

    private sealed class _RunnerProbe(Action action)
    {
        public void Run() => action();
    }

    private static RetryTestCase _CreateSingleMethodTestCase(Type probeType, int maxRetries)
    {
        var assembly = new XunitTestAssembly(typeof(RetryAttributeTests).Assembly, configFilePath: null);
        var collection = new XunitTestCollection(
            assembly,
            collectionDefinition: null,
            disableParallelization: false,
            displayName: "retry-runner-tests",
            uniqueID: "runner-collection-id"
        );
        var testClass = new XunitTestClass(probeType, collection, uniqueID: "runner-class-id");
        var method = probeType.GetMethod("Run")!;
        var testMethod = new XunitTestMethod(testClass, method, testMethodArguments: [], uniqueID: "runner-method-id");

        return new RetryTestCase(maxRetries, testMethod, "runner-probe", "runner-case-id", @explicit: false);
    }

    private static XunitTestMethod _CreateTestMethod(string methodName)
    {
        var assembly = new XunitTestAssembly(typeof(RetryAttributeTests).Assembly, configFilePath: null);
        var collection = new XunitTestCollection(
            assembly,
            collectionDefinition: null,
            disableParallelization: false,
            displayName: "retry-tests",
            uniqueID: "collection-id"
        );
        var testClass = new XunitTestClass(typeof(RetryAttributeTests), collection, uniqueID: "class-id");
        var method = typeof(RetryAttributeTests).GetMethod(methodName)!;

        return new XunitTestMethod(testClass, method, testMethodArguments: [], uniqueID: "method-id");
    }

    private static void _AssertAttempt(string key, int expectedSuccessfulAttempt)
    {
        var attempt = _Attempts.AddOrUpdate(key, 1, static (_, current) => current + 1);

        if (attempt == expectedSuccessfulAttempt)
        {
            _Attempts.TryRemove(key, out _);
        }

        attempt.Should().Be(expectedSuccessfulAttempt);
    }
}
