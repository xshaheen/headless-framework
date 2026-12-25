// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.ExceptionServices;
using Tests.RequestReply;
using static Tests.Capabilities.TransportConformanceScenario;
using ConsumerBase = Tests.TransportConsumerConformanceTestsBase;
using RequestReplyBase = Tests.RequestReply.TransportRequestReplyConformanceTestsBase;

namespace Tests.Capabilities;

/// <summary>Strongly typed link from one manifest cell to an executable provider test.</summary>
[PublicAPI]
public sealed record TransportConformanceTestBinding(
    TransportConformanceScenario Scenario,
    Type TestClass,
    string TestMethod
);

/// <summary>Validates that every supported manifest cell is backed by a discoverable test.</summary>
[PublicAPI]
public static class TransportConformanceTestBindings
{
    /// <summary>Creates scenario bindings targeting test methods declared on <typeparamref name="TTest"/>.</summary>
    public static IReadOnlyList<TransportConformanceTestBinding> For<TTest>(
        params (TransportConformanceScenario Scenario, string Method)[] entries
    ) => [.. entries.Select(entry => new TransportConformanceTestBinding(entry.Scenario, typeof(TTest), entry.Method))];

    /// <summary>Creates bindings for shared <see cref="TransportConsumerConformanceTestsBase"/> scenarios.</summary>
    public static IReadOnlyList<TransportConformanceTestBinding> ForConsumer<TTest>(
        params TransportConformanceScenario[] scenarios
    )
        where TTest : TransportConsumerConformanceTestsBase =>
        [
            .. scenarios.Select(scenario => new TransportConformanceTestBinding(
                scenario,
                typeof(TTest),
                scenario switch
                {
                    QueueRoundTrip or HeaderRoundTrip => nameof(
                        ConsumerBase.should_round_trip_queue_message_body_and_headers
                    ),
                    EmptyBodyDispatch => nameof(ConsumerBase.should_dispatch_empty_message_body),
                    CommitSettlement => nameof(ConsumerBase.should_commit_real_delivery_and_prevent_redelivery),
                    RejectRedelivery => nameof(ConsumerBase.should_reject_real_delivery_and_observe_redelivery),
                    StaleSettlement => nameof(
                        ConsumerBase.should_not_settle_another_delivery_when_a_settled_value_is_used_again
                    ),
                    HandlerFailureRedelivery => nameof(
                        ConsumerBase.should_keep_the_delivery_and_the_listener_when_the_callback_throws
                    ),
                    BoundedGracefulShutdown => nameof(ConsumerBase.should_shutdown_idle_consumer_within_bound),
                    HeaderBuilderFailureRedelivery => nameof(
                        ConsumerBase.should_redeliver_then_give_up_when_the_header_builder_fails_transiently
                    ),
                    DeadLetterSingleCopy => nameof(
                        ConsumerBase.should_keep_one_dead_letter_copy_and_settle_the_original_once
                    ),
                    StandardHeaderRoundTrip => nameof(ConsumerBase.should_round_trip_every_standard_header_unchanged),
                    HandlerConcurrencyCap => nameof(
                        ConsumerBase.should_never_hand_over_more_deliveries_at_once_than_the_requested_concurrency
                    ),
                    PerKeyOrdering => nameof(ConsumerBase.should_deliver_the_messages_of_one_key_in_publish_order),
                    BodySizeLimit => nameof(
                        ConsumerBase.should_round_trip_a_body_at_the_size_limit_and_refuse_one_byte_more
                    ),
                    MessageExpiry => nameof(
                        ConsumerBase.should_not_deliver_a_message_that_expired_before_it_was_consumed
                    ),
                    _ => throw new ArgumentOutOfRangeException(
                        nameof(scenarios),
                        scenario,
                        $"{scenario} is not a shared {nameof(TransportConsumerConformanceTestsBase)} scenario."
                    ),
                }
            )),
        ];

    /// <summary>Creates bindings for shared <see cref="BrokerFaultTestsBase"/> scenarios.</summary>
    public static IReadOnlyList<TransportConformanceTestBinding> ForBrokerFaults<TTest>(
        params TransportConformanceScenario[] scenarios
    )
        where TTest : BrokerFaultTestsBase =>
        [
            .. scenarios.Select(scenario => new TransportConformanceTestBinding(
                scenario,
                typeof(TTest),
                scenario switch
                {
                    ConsumerPauseRecovery => nameof(
                        BrokerFaultTestsBase.should_resume_delivery_once_after_consumer_pause
                    ),
                    BrokerInterruptionRecovery => nameof(
                        BrokerFaultTestsBase.should_resume_delivery_once_after_broker_restart
                    ),
                    ReadFaultEndsListening => nameof(
                        BrokerFaultTestsBase.should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription
                    ),
                    _ => throw new ArgumentOutOfRangeException(
                        nameof(scenarios),
                        scenario,
                        $"{scenario} is not a shared {nameof(BrokerFaultTestsBase)} scenario."
                    ),
                }
            )),
        ];

    /// <summary>Creates bindings for shared <see cref="NetworkFaultTestsBase"/> scenarios plus any provider-specific ones.</summary>
    public static IReadOnlyList<TransportConformanceTestBinding> ForNetworkFaults<TTest>(
        params (TransportConformanceScenario Scenario, string Method)[] extra
    )
        where TTest : NetworkFaultTestsBase =>
        [
            .. For<TTest>(
                (
                    ConnectionDropRecovery,
                    nameof(NetworkFaultTestsBase.should_resume_delivery_once_after_the_connection_is_dropped)
                ),
                (
                    PublishDuringOutage,
                    nameof(NetworkFaultTestsBase.should_keep_consuming_after_publishes_during_an_outage)
                ),
                (
                    UnacknowledgedDeliveryRecovery,
                    nameof(
                        NetworkFaultTestsBase.should_run_an_unacknowledged_delivery_once_on_another_host_when_its_host_died
                    )
                )
            ),
            .. For<TTest>(extra),
        ];

    /// <summary>Creates bindings for the full <see cref="TransportRequestReplyConformanceTestsBase"/> suite.</summary>
    public static IReadOnlyList<TransportConformanceTestBinding> ForRequestReply<TTest>()
        where TTest : TransportRequestReplyConformanceTestsBase =>
        For<TTest>(
            (RequestReplyRoundTrip, nameof(RequestReplyBase.should_return_the_typed_response_of_a_request)),
            (RequestReplyCallerIsolation, nameof(RequestReplyBase.should_give_each_caller_only_its_own_replies)),
            (RequestReplyCallerIsolation, nameof(RequestReplyBase.should_never_deliver_a_reply_to_a_restarted_caller)),
            (
                RequestReplyForeignAddressRefusal,
                nameof(RequestReplyBase.should_never_write_a_reply_to_a_foreign_reply_address)
            ),
            (RequestReplyCallerCleanup, nameof(RequestReplyBase.should_leave_no_reply_objects_after_the_caller_stops))
        );

    public static async Task ExecuteSupportedScenariosAsync(
        TransportConformanceProfile profile,
        IEnumerable<TransportConformanceTestBinding> bindings,
        Func<Type, object> createTestClass
    )
    {
        var materialized = bindings.ToList();
        var errors = GetValidationErrors(profile, materialized);
        if (errors.Count != 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        }

        foreach (var binding in materialized.DistinctBy(binding => (binding.TestClass, binding.TestMethod)))
        {
            var method = _GetTestMethod(binding)!;
            var instance = method.IsStatic ? null : createTestClass(binding.TestClass);
            var lifetime = instance as IAsyncLifetime;

            try
            {
                if (lifetime is not null)
                {
                    await lifetime.InitializeAsync().ConfigureAwait(false);
                }

                var result = method.Invoke(instance, null);
                if (result is Task task)
                {
                    await task.ConfigureAwait(false);
                }
                else if (result is ValueTask valueTask)
                {
                    await valueTask.ConfigureAwait(false);
                }
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            }
            finally
            {
                if (lifetime is not null)
                {
                    await lifetime.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    public static IReadOnlyList<string> GetValidationErrors(
        TransportConformanceProfile profile,
        IEnumerable<TransportConformanceTestBinding> bindings
    )
    {
        var errors = new List<string>();
        var materialized = bindings.ToList();
        var bindingsByScenario = materialized.ToLookup(binding => binding.Scenario);

        // Every provider's evidence test passes its bindings through here, so this is the one place that sees which
        // test backs which cell; the scheduled run exports them to tell simulator drift from a provider failure.
        ConformanceEvidenceExport.RecordBindings(profile, materialized);

        foreach (var (scenario, support) in profile.Scenarios)
        {
            if (support.Status == ConformanceStatus.Supported && !bindingsByScenario.Contains(scenario))
            {
                errors.Add($"{profile.Provider}: Supported {scenario} has no executable test binding.");
            }
        }

        foreach (var binding in bindingsByScenario.SelectMany(group => group))
        {
            _ValidateBinding(profile, binding, errors);
        }

        return errors;
    }

    private static void _ValidateBinding(
        TransportConformanceProfile profile,
        TransportConformanceTestBinding binding,
        ICollection<string> errors
    )
    {
        if (
            !profile.Scenarios.TryGetValue(binding.Scenario, out var support)
            || support.Status != ConformanceStatus.Supported
        )
        {
            errors.Add(
                $"{profile.Provider}: {binding.Scenario} binds executable evidence but is not declared Supported."
            );
            return;
        }

        var method = _GetTestMethod(binding);
        if (method is null)
        {
            errors.Add(
                $"{profile.Provider}: {binding.Scenario} evidence method "
                    + $"{binding.TestClass.FullName}.{binding.TestMethod} does not exist."
            );
            return;
        }

        // Bound methods are invoked directly by ExecuteSupportedScenariosAsync, so a theory's data cannot be supplied.
        foreach (var problem in TestMethodExecutability.GetProblems(method, allowTheoryData: false))
        {
            errors.Add(
                $"{profile.Provider}: {binding.Scenario} evidence method "
                    + $"{binding.TestClass.FullName}.{binding.TestMethod} {problem}."
            );
        }
    }

    private static MethodInfo? _GetTestMethod(TransportConformanceTestBinding binding)
    {
        return binding.TestClass.GetMethod(
            binding.TestMethod,
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
        );
    }
}
