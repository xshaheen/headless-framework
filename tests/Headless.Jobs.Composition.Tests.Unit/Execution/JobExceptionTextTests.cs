// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests.Execution;

/// <summary>
/// A failed attempt stores its exception as JSON on the run row and the attempt row. Whatever the handler threw, that
/// JSON must stay within the stored limit and stay readable, with a marker where text was cut.
/// </summary>
public sealed class JobExceptionTextTests : TestBase
{
    [Fact]
    public void a_huge_message_is_stored_as_bounded_valid_json_that_says_it_was_cut()
    {
        var exception = new InvalidOperationException(new string('m', 1024 * 1024));

        var stored = ExceptionDetailClassForSerialization.Serialize(exception);

        stored.Length.Should().BeLessThanOrEqualTo(JobExceptionText.StoredMaxLength);
        var detail = _Read(stored);
        detail.Type.Should().Be(typeof(InvalidOperationException).FullName);
        detail.Message.Should().EndWith(JobExceptionText.TruncationMarker);
        detail.Message.Should().StartWith("mmmm");
    }

    [Fact]
    public void text_that_escaping_lengthens_still_fits_the_stored_limit()
    {
        // A control character serializes as six characters, so the fields alone fitting is not enough.
        var exception = new InvalidOperationException(new string('\u0001', 64 * 1024));

        var stored = ExceptionDetailClassForSerialization.Serialize(exception);

        stored.Length.Should().BeLessThanOrEqualTo(JobExceptionText.StoredMaxLength);
        var message = _Read(stored).Message;
        message.Should().EndWith(JobExceptionText.TruncationMarker);
        message.Length.Should().BeGreaterThan(500, "only the escaping overshoot is cut, not the whole message");
    }

    [Fact]
    public void a_long_inner_chain_is_cut_from_the_stack_and_keeps_the_message()
    {
        // The inner chain is already capped at five exceptions, so each carries enough text to overrun the limit.
        var inner = Enumerable
            .Range(0, 5)
            .Select(i => new InvalidOperationException($"inner {i} " + new string('i', 2000)))
            .ToArray();
        var exception = new AggregateException("outer message", inner);

        var stored = ExceptionDetailClassForSerialization.Serialize(exception);

        stored.Length.Should().BeLessThanOrEqualTo(JobExceptionText.StoredMaxLength);
        var detail = _Read(stored);
        detail.Message.Should().StartWith("outer message");
        detail.StackTrace.Should().EndWith(JobExceptionText.TruncationMarker);
    }

    [Fact]
    public void a_short_exception_is_stored_whole()
    {
        var exception = new InvalidOperationException("boom");

        var detail = _Read(ExceptionDetailClassForSerialization.Serialize(exception));

        detail.Message.Should().Be("boom");
    }

    [Fact]
    public void the_stored_message_and_inner_chain_are_masked_when_a_text_masker_is_given()
    {
        // The row outlives the process and the dashboard shows it, so an id in any exception of the chain is masked.
        var exception = new InvalidOperationException(
            "charge for 29001011234567 failed",
            new FormatException("card of 29001011234567 is invalid")
        );

        var detail = _Read(ExceptionDetailClassForSerialization.Serialize(exception, new NationalIdMasker()));

        detail.Message.Should().Be("charge for *** failed");
        detail.StackTrace.Should().Contain("card of *** is invalid").And.NotContain("29001011234567");
    }

    [Fact]
    public void a_plain_reason_is_bounded_for_the_store_and_for_a_tag()
    {
        var reason = new string('r', 10_000);

        JobExceptionText.ForStore(reason).Should().HaveLength(JobExceptionText.StoredMaxLength);
        JobExceptionText.ForTag(reason).Should().HaveLength(JobExceptionText.TagMaxLength);
        JobExceptionText.ForTag("short").Should().Be("short");
        JobExceptionText.ForTag(null).Should().BeNull();
    }

    [Fact]
    public void dispatch_frames_are_removed_and_the_application_and_job_context_frames_stay()
    {
        var trace = _Trace(
            "   at Headless.Jobs.JobContext.SetResult[T](JobStepKey`1 key, T value) in JobContext.cs:line 283",
            "   at Shop.ShipOrder.ExecuteAsync(JobContext context, CancellationToken cancellationToken)",
            "   at Shop.ShopModule.InvokeJob_Shop_ShipOrder(IServiceProvider serviceProvider, JobContext context, CancellationToken cancellationToken)",
            "   at Headless.Jobs.JobsExecutionTaskHandler.<>c.<Run>g__terminal|47(CancellationToken innerToken)",
            "   at Shop.AuditMiddleware.InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken)",
            "   at Headless.Jobs.CultureRestoreExecuteMiddleware.InvokeAsync(JobExecuteContext context)",
            "   at System.Runtime.CompilerServices.AsyncHelpers.TransparentAwait(Task task)",
            "   at Headless.Jobs.JobMiddlewarePipeline.DispatchExecuteAsync(JobExecuteContext context)",
            "   at Headless.Jobs.JobsRetryPipeline.<>c.<ExecuteAsync>b__9_0(ResilienceContext context)",
            "   at Polly.Outcome.FromValueTaskAsync(ValueTask valueTask)",
            "--- End of stack trace from previous location ---",
            "   at Polly.ResiliencePipeline.ExecuteAsync(Func`2 callback)"
        );

        var stripped = JobExceptionText.StripDispatchFrames(trace);

        stripped
            .Should()
            .Be(
                _Trace(
                    "   at Headless.Jobs.JobContext.SetResult[T](JobStepKey`1 key, T value) in JobContext.cs:line 283",
                    "   at Shop.ShipOrder.ExecuteAsync(JobContext context, CancellationToken cancellationToken)",
                    "   at Shop.AuditMiddleware.InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken)"
                )
            );
    }

    [Fact]
    public void the_state_machine_frame_of_a_generated_invoker_is_removed()
    {
        // The shape Native AOT writes: it names the state machine of an async method, not the method.
        var trace = _Trace(
            "   at Shop.ShipOrder.<ExecuteAsync>d__0.MoveNext()",
            "--- End of stack trace from previous location ---",
            "   at Shop.ShopModule.<InvokeJob_Shop_ShipOrder>d__4.MoveNext()",
            "--- End of stack trace from previous location ---",
            "   at Headless.Jobs.JobsExecutionTaskHandler.<Run>d__7.MoveNext()"
        );

        var stripped = JobExceptionText.StripDispatchFrames(trace);

        stripped.Should().Be("   at Shop.ShipOrder.<ExecuteAsync>d__0.MoveNext()");
    }

    [Fact]
    public void the_generated_invoker_frame_without_parameter_names_is_removed()
    {
        // Native AOT writes parameter types only.
        var trace = _Trace(
            "   at Shop.ShipOrder.ExecuteAsync(JobContext`1, CancellationToken)",
            "   at Shop.ShopModule.InvokeJob_Shop_ShipOrder(IServiceProvider, JobContext, CancellationToken)"
        );

        var stripped = JobExceptionText.StripDispatchFrames(trace);

        stripped.Should().Be("   at Shop.ShipOrder.ExecuteAsync(JobContext`1, CancellationToken)");
    }

    [Fact]
    public void each_exception_of_a_chain_is_cleaned_and_keeps_only_boundaries_between_frames()
    {
        var trace = _Trace(
            "### AggregateException:",
            "InvalidOperationException: first",
            "   at Shop.Stock.Reserve()",
            "--- End of stack trace from previous location ---",
            "   at Shop.ShipOrder.ExecuteAsync()",
            "--- End of stack trace from previous location ---",
            "   at Headless.Jobs.JobsExecutionTaskHandler.Run()",
            "TimeoutException: second",
            "   at Shop.Payments.Charge()",
            "--- End of stack trace from previous location ---",
            "   at Headless.Jobs.JobsThreadPool.JobsTaskScheduler.Run()",
            "###"
        );

        var stripped = JobExceptionText.StripDispatchFrames(trace);

        stripped
            .Should()
            .Be(
                _Trace(
                    "### AggregateException:",
                    "InvalidOperationException: first",
                    "   at Shop.Stock.Reserve()",
                    "--- End of stack trace from previous location ---",
                    "   at Shop.ShipOrder.ExecuteAsync()",
                    "TimeoutException: second",
                    "   at Shop.Payments.Charge()",
                    "###"
                )
            );
    }

    [Fact]
    public void the_frame_that_threw_stays_even_when_it_is_a_dispatch_frame()
    {
        var trace = _Trace(
            "   at Headless.Jobs.JobsExecutionTaskHandler.Run()",
            "   at Headless.Jobs.JobMiddlewarePipeline.Dispatch()"
        );

        var stripped = JobExceptionText.StripDispatchFrames(trace);

        stripped.Should().Be("   at Headless.Jobs.JobsExecutionTaskHandler.Run()");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   at Shop.ShipOrder.ExecuteAsync()\r\n   at Shop.Program.Main()")]
    public void a_trace_without_dispatch_frames_is_returned_as_it_was(string? trace)
    {
        JobExceptionText.StripDispatchFrames(trace).Should().Be(trace);
    }

    [Fact]
    public void dispatch_frames_are_removed_before_the_stored_stack_is_masked_and_cut()
    {
        // Dispatch frames longer than the whole budget sit above the frame that carries the id.
        var dispatch = Enumerable.Repeat("   at Headless.Jobs.JobsExecutionTaskHandler.Run()", 200);
        var exception = new TracedException(
            _Trace(["   at Shop.ShipOrder.ExecuteAsync()", .. dispatch, "   at Shop.Charge_29001011234567()"])
        );

        var detail = _Read(ExceptionDetailClassForSerialization.Serialize(exception, new NationalIdMasker()));

        detail.StackTrace.Should().Be(_Trace("   at Shop.ShipOrder.ExecuteAsync()", "   at Shop.Charge_***()"));
    }

    private sealed class TracedException(string stackTrace) : Exception("boom")
    {
        public override string StackTrace => stackTrace;
    }

    private static string _Trace(params string[] lines) => string.Join(Environment.NewLine, lines);

    private sealed class NationalIdMasker : ILogTextMasker
    {
        public string Mask(string text) => text.Replace("29001011234567", "***", StringComparison.Ordinal);

        public Exception Mask(Exception exception) => exception;
    }

    private static ExceptionDetailClassForSerialization _Read(string stored) =>
        JsonSerializer.Deserialize(stored, JobsExceptionJsonContext.Default.ExceptionDetailClassForSerialization)!;
}
