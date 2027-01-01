// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Guarantees;

namespace Tests.RequestReply;

/// <summary>
/// The shared request/reply suite as executable tests. A provider leaf supplies only its driver; every scenario of
/// <see cref="TransportRequestReplyConformance"/> runs once per leaf.
/// </summary>
public abstract class TransportRequestReplyConformanceTestsBase : TestBase
{
    /// <summary>Creates the driver one scenario runs against.</summary>
    protected abstract ValueTask<TransportProviderConformanceDriver> CreateDriverAsync();

    /// <summary>
    /// Optional timeout override for timeout/late-reply scenarios; <see langword="null"/> uses the harness default
    /// (3 seconds for real brokers, shorter for in-process drivers).
    /// </summary>
    protected virtual TimeSpan? ImpatientTimeout => null;

    [Fact]
    public async Task should_return_the_typed_response_of_a_request() =>
        await TransportRequestReplyConformance.AssertRoundTripAsync(await CreateDriverAsync(), AbortToken);

    [Fact]
    public async Task should_return_the_responder_subtype_of_a_polymorphic_response_contract() =>
        await TransportRequestReplyConformance.AssertPolymorphicResponseRoundTripAsync(
            await CreateDriverAsync(),
            AbortToken
        );

    [Fact]
    public async Task should_return_the_error_the_responder_returned() =>
        await TransportRequestReplyConformance.AssertReturnedErrorReachesTheCallerAsync(
            await CreateDriverAsync(),
            AbortToken
        );

    [Fact]
    public async Task should_carry_the_responder_headers_back_to_the_caller() =>
        await TransportRequestReplyConformance.AssertReplyHeadersRoundTripAsync(await CreateDriverAsync(), AbortToken);

    [Fact]
    [Guarantee("MSG-RR-01")]
    public async Task should_give_each_caller_only_its_own_replies() =>
        await TransportRequestReplyConformance.AssertCallersReceiveOnlyTheirOwnRepliesAsync(
            await CreateDriverAsync(),
            AbortToken
        );

    [Fact]
    [Guarantee("MSG-RR-04")]
    public async Task should_fault_a_request_whose_responder_fails() =>
        await TransportRequestReplyConformance.AssertResponderFailureFaultsTheCallAsync(
            await CreateDriverAsync(),
            AbortToken
        );

    [Fact]
    public async Task should_fault_a_request_with_no_responder_without_running_the_plain_consumer() =>
        await TransportRequestReplyConformance.AssertPlainConsumerFaultsWithNoResponderAsync(
            await CreateDriverAsync(),
            AbortToken
        );

    [Fact]
    public async Task should_time_out_a_request_whose_responder_stopped() =>
        await TransportRequestReplyConformance.AssertTimeoutWithoutRunningResponderAsync(
            await CreateDriverAsync(),
            ImpatientTimeout,
            AbortToken
        );

    [Fact]
    [Guarantee("MSG-RR-04")]
    public async Task should_drop_a_reply_that_arrives_after_its_call_timed_out() =>
        await TransportRequestReplyConformance.AssertLateReplyIsDroppedAsync(
            await CreateDriverAsync(),
            ImpatientTimeout,
            AbortToken
        );

    [Fact]
    [Guarantee("MSG-RR-02")]
    public async Task should_never_write_a_reply_to_a_foreign_reply_address() =>
        await TransportRequestReplyConformance.AssertForeignReplyAddressIsNeverWrittenAsync(
            await CreateDriverAsync(),
            AbortToken
        );

    [Fact]
    [Guarantee("MSG-RR-03")]
    public async Task should_never_deliver_a_reply_to_a_restarted_caller() =>
        await TransportRequestReplyConformance.AssertRestartedCallerNeverReceivesOldRepliesAsync(
            await CreateDriverAsync(),
            AbortToken
        );

    [Fact]
    public async Task should_carry_the_tenant_from_caller_to_responder_and_back() =>
        await TransportRequestReplyConformance.AssertTenantFlowsBothWaysAsync(await CreateDriverAsync(), AbortToken);

    [Fact]
    public async Task should_leave_no_reply_objects_after_the_caller_stops() =>
        await TransportRequestReplyConformance.AssertStoppedCallerLeavesNoReplyObjectsAsync(
            await CreateDriverAsync(),
            AbortToken
        );
}
