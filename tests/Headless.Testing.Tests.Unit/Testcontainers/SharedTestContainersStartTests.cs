// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Docker.DotNet;
using DotNet.Testcontainers.Containers;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;

namespace Tests.Testcontainers;

public sealed class SharedTestContainersStartTests : TestBase
{
    [Fact]
    public async Task should_start_one_fixture_at_a_time_when_fixtures_in_one_process_share_a_container()
    {
        // given — the first fixture's start is still in progress when the second asks for the same container
        var name = $"shared-{Guid.NewGuid():N}";
        var firstStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builds = 0;
        var first = Substitute.For<IContainer>();
        first.StartAsync(Arg.Any<CancellationToken>()).Returns(firstStart.Task);
        var second = Substitute.For<IContainer>();
        second.StartAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var firstRun = SharedTestContainers.StartSharedAsync(
            name,
            () =>
            {
                builds++;
                return first;
            },
            AbortToken
        );
        var secondRun = SharedTestContainers.StartSharedAsync(
            name,
            () =>
            {
                builds++;
                return second;
            },
            AbortToken
        );

        // then — the second fixture has not built a container while the first is starting
        builds.Should().Be(1, "a second create would race the first for the container name");
        secondRun.IsCompleted.Should().BeFalse();

        // when
        firstStart.SetResult();

        // then — the second fixture starts once the first finished, attaching to the container the first created
        (await firstRun).Should().BeSameAs(first);
        (await secondRun).Should().BeSameAs(second);
        builds.Should().Be(2);
    }

    [Fact]
    public async Task should_start_fixtures_of_different_containers_without_waiting_for_each_other()
    {
        // given
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = Substitute.For<IContainer>();
        slow.StartAsync(Arg.Any<CancellationToken>()).Returns(pending.Task);
        var fast = Substitute.For<IContainer>();
        fast.StartAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        // when
        var slowRun = SharedTestContainers.StartSharedAsync($"shared-{Guid.NewGuid():N}", () => slow, AbortToken);
        var fastResult = await SharedTestContainers.StartSharedAsync(
            $"shared-{Guid.NewGuid():N}",
            () => fast,
            AbortToken
        );

        // then
        fastResult.Should().BeSameAs(fast);
        slowRun.IsCompleted.Should().BeFalse();
        pending.SetResult();
        (await slowRun).Should().BeSameAs(slow);
    }

    [Fact]
    public async Task should_start_again_when_the_image_was_not_downloaded()
    {
        // given
        var container = Substitute.For<IContainer>();
        container
            .StartAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(_MissingImage()), Task.CompletedTask);

        // when
        var started = await SharedTestContainers.StartSharedAsync(
            $"shared-{Guid.NewGuid():N}",
            () => container,
            AbortToken,
            imagePullDelay: TimeSpan.Zero
        );

        // then
        started.Should().BeSameAs(container);
        await container.Received(2).StartAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_report_the_missing_image_when_no_start_downloads_it()
    {
        // given
        var container = Substitute.For<IContainer>();
        container.StartAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromException(_MissingImage()));

        // when
        var act = () =>
            SharedTestContainers.StartSharedAsync(
                $"shared-{Guid.NewGuid():N}",
                () => container,
                AbortToken,
                imagePullDelay: TimeSpan.Zero
            );

        // then
        await act.Should().ThrowExactlyAsync<DockerImageNotFoundException>();
        await container.Received(3).StartAsync(Arg.Any<CancellationToken>());
    }

    private static DockerImageNotFoundException _MissingImage()
    {
        return new DockerImageNotFoundException(HttpStatusCode.NotFound, "No such image");
    }
}
