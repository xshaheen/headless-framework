using Headless.Jobs;
using Headless.Primitives;

namespace Tests;

public sealed class JobExecutionStateTests
{
    [Fact]
    public void set_property_tracks_updated_properties()
    {
        var context = new JobExecutionState() { FunctionName = "Test" };

        context
            .SetProperty(c => c.Status, JobStatus.InProgress)
            .SetProperty(c => c.ElapsedMilliseconds, 123L)
            .SetProperty(c => c.ReleaseLock, true);

        var updated = context.PropertiesToUpdate;

        updated
            .Should()
            .Contain(
                new[]
                {
                    nameof(JobExecutionState.Status),
                    nameof(JobExecutionState.ElapsedMilliseconds),
                    nameof(JobExecutionState.ReleaseLock),
                }
            );

        updated.Should().HaveCount(3);
        context.Status.Should().Be(JobStatus.InProgress);
        context.ElapsedMilliseconds.Should().Be(123L);
        context.ReleaseLock.Should().BeTrue();
    }

    [Fact]
    public void reset_update_props_clears_tracked_properties()
    {
        var context = new JobExecutionState() { FunctionName = "Test" };

        context.SetProperty(c => c.Status, JobStatus.Succeeded).SetProperty(c => c.ElapsedMilliseconds, 500L);

        context.PropertiesToUpdate.Should().NotBeEmpty();

        context.ResetUpdateProps();

        context.PropertiesToUpdate.Should().BeEmpty();
    }

    [Fact]
    public void reset_update_props_does_not_reset_property_values()
    {
        var context = new JobExecutionState() { FunctionName = "Test" };

        context.SetProperty(c => c.Status, JobStatus.Succeeded).SetProperty(c => c.ElapsedMilliseconds, 250L);

        context.ResetUpdateProps();

        context.Status.Should().Be(JobStatus.Succeeded);
        context.ElapsedMilliseconds.Should().Be(250L);
        context.PropertiesToUpdate.Should().BeEmpty();
    }

    [Fact]
    public void properties_to_update_defaults_to_empty_set_and_tracks_updates()
    {
        var context = new JobExecutionState() { FunctionName = "Test" };

        context.PropertiesToUpdate.Should().BeEmpty();

        context.SetProperty(c => c.Status, JobStatus.InProgress);

        var updated = context.PropertiesToUpdate;
        updated.Should().NotBeNull();
        updated.Should().Contain(nameof(JobExecutionState.Status));
    }

    [Fact]
    public void set_property_allows_multiple_updates_to_same_property()
    {
        var context = new JobExecutionState() { FunctionName = "Test" };

        context.SetProperty(c => c.Status, JobStatus.InProgress).SetProperty(c => c.Status, JobStatus.Failed);

        context.Status.Should().Be(JobStatus.Failed);

        var updated = context.PropertiesToUpdate;
        updated.Should().Contain(nameof(JobExecutionState.Status));
        updated.Should().ContainSingle();
    }

    [Fact]
    public void set_property_throws_for_non_property_expression()
    {
        var context = new JobExecutionState() { FunctionName = "Test" };

        Action act = () => context.SetProperty(c => c.ElapsedMilliseconds + 1, 10L);

        act.Should().Throw<ArgumentException>().WithMessage("*Expression must point to a property*");
    }

    [Fact]
    public void time_job_children_defaults_to_empty_list_and_can_add()
    {
        var context = new JobExecutionState() { FunctionName = "Test" };

        context.TimeJobChildren.Should().NotBeNull();
        context.TimeJobChildren.Should().BeEmpty();

        var child = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            ParentId = Guid.NewGuid(),
            FunctionName = "ChildFunction",
        };

        context.TimeJobChildren.Add(child);

        context.TimeJobChildren.Should().ContainSingle();
        context.TimeJobChildren.Single().FunctionName.Should().Be("ChildFunction");
    }

    [Fact]
    public void cached_delegate_and_priority_can_be_assigned()
    {
        var context = new JobExecutionState() { FunctionName = "Test" };
        JobFunctionDelegate handler = (_, _, _) => Task.FromResult(Result.Success);

        context.CachedDelegate = handler;
        context.CachedPriority = JobPriority.High;

        context.CachedDelegate.Should().BeSameAs(handler);
        context.CachedPriority.Should().Be(JobPriority.High);
    }

    [Fact]
    public void set_property_supports_array_and_string_properties()
    {
        var context = new JobExecutionState() { FunctionName = "Test" };
        TimeSpan[] delays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
        const string exceptionDetails = "Something went wrong";

        context.SetProperty(c => c.RetryDelays, delays).SetProperty(c => c.ExceptionDetails, exceptionDetails);

        context.RetryDelays.Should().BeSameAs(delays);
        context.ExceptionDetails.Should().Be(exceptionDetails);

        var updated = context.PropertiesToUpdate;
        updated
            .Should()
            .Contain(new[] { nameof(JobExecutionState.RetryDelays), nameof(JobExecutionState.ExceptionDetails) });
    }
}
