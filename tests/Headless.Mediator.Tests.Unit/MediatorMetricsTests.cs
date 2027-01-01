// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using FluentValidation;
using Headless.Hosting;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>What one send records on the mediator's meter.</summary>
public sealed class MediatorMetricsTests : TestBase
{
    private const string _Duration = "headless.mediator.request.duration";

    [Fact]
    public async Task should_time_a_send_that_succeeds()
    {
        var point = await _MeasureAsync(new Act(() => Result.Success));

        point.Unit.Should().Be("s");
        point.Value.Should().BeGreaterThanOrEqualTo(0);
        point
            .Tags.Should()
            .BeEquivalentTo(
                new Dictionary<string, object?>
                {
                    ["headless.mediator.request"] = typeof(Act).FullName,
                    ["headless.mediator.outcome"] = "success",
                }
            );
    }

    [Fact]
    public async Task should_carry_the_code_of_a_returned_error()
    {
        var point = await _MeasureAsync(new Act(() => new ConflictError("shop:sold_out", "Sold out.")));

        _ShouldEndWith(point, "failure", "shop:sold_out");
    }

    [Fact]
    public async Task should_record_a_failed_validation_as_a_failure()
    {
        var point = await _MeasureAsync(new Act(() => Result.Success, Name: ""));

        _ShouldEndWith(point, "failure", CommonErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task should_carry_the_code_of_a_thrown_error()
    {
        var point = await _MeasureAsync(
            new Act(() => throw new ConflictError("shop:sold_out", "Sold out.").ToException())
        );

        _ShouldEndWith(point, "exception", "shop:sold_out");
    }

    [Fact]
    public async Task should_carry_the_type_of_any_other_exception()
    {
        var point = await _MeasureAsync(new Act(() => throw new TimeoutException()));

        _ShouldEndWith(point, "exception", "System.TimeoutException");
    }

    [Fact]
    public async Task should_record_a_send_its_caller_canceled()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        await source.CancelAsync();

        var point = await _MeasureAsync(
            new Act(() => throw new OperationCanceledException(source.Token)),
            source.Token
        );

        _ShouldEndWith(point, "canceled", errorType: null);
    }

    [Fact]
    public async Task should_record_a_cancellation_the_caller_did_not_ask_for_as_an_exception()
    {
        var point = await _MeasureAsync(new Act(() => throw new OperationCanceledException()));

        _ShouldEndWith(point, "exception", "System.OperationCanceledException");
    }

    // Sends once, lets whatever the handler threw pass, and returns the one point of this test's own host.
    private async Task<TelemetryRecorder.Measurement> _MeasureAsync(Act request, CancellationToken? token = null)
    {
        var services = new ServiceCollection();
        services.AddModule<TestAssemblyModule>();
        await using var provider = services.BuildServiceProvider();
        using var recorder = TelemetryRecorder.ForMeterFactory(
            provider.GetRequiredService<IMeterFactory>(),
            MediatorDiagnostics.MeterName
        );
        await using var scope = provider.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        _ = await Record.ExceptionAsync(async () => _ = await sender.Send(request, token ?? AbortToken));

        return recorder.Of(_Duration).Should().ContainSingle().Subject;
    }

    private static void _ShouldEndWith(TelemetryRecorder.Measurement point, string outcome, string? errorType)
    {
        point.Tags["headless.mediator.outcome"].Should().Be(outcome);
        point.Tags.GetValueOrDefault("error.type").Should().Be(errorType);
    }

    internal sealed record Act(Func<Result> Run, string Name = "name") : IRequest;

    internal sealed class ActValidator : AbstractValidator<Act>
    {
        public ActValidator() => RuleFor(x => x.Name).NotEmpty();
    }

    internal sealed class ActHandler : IRequestHandler<Act>
    {
        public ValueTask<Result> HandleAsync(Act request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(request.Run());
    }
}
