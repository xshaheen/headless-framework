// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using Docker.DotNet;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Volumes;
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

    [Fact]
    public async Task should_dispose_private_container_when_start_fails()
    {
        // given
        var container = Substitute.For<IContainer>();
        container
            .StartAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new TimeoutException("wait strategy timed out")));

        // when
        var act = () => SharedTestContainers.StartAsync(sharedName: null, () => container, AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<TimeoutException>();
        await container.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_not_dispose_shared_container_when_start_fails()
    {
        // given
        var container = Substitute.For<IContainer>();
        container
            .StartAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new TimeoutException("wait strategy timed out")));

        // when
        var act = () =>
            SharedTestContainers.StartSharedAsync($"shared-{Guid.NewGuid():N}", () => container, AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<TimeoutException>();
        await container.DidNotReceive().DisposeAsync();
    }

    [Fact]
    public async Task should_dispose_private_container_when_post_start_initialization_fails_and_preserve_primary_error()
    {
        // given
        var container = Substitute.For<IContainer>();
        container.StartAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        container.DisposeAsync().Returns(ValueTask.FromException(new InvalidOperationException("cleanup failure")));

        // when
        var act = () =>
            SharedTestContainers.StartAsync(
                sharedName: null,
                () => container,
                static (_, _) => Task.FromException(new TimeoutException("port check failed")),
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<TimeoutException>();
        await container.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_refuse_relative_lease_directory_before_creating_lease_volume()
    {
        // given
        var leases = new ConcurrentDictionary<string, IVolume>(StringComparer.Ordinal);
        using var gate = new SemaphoreSlim(1, 1);
        var buildCalled = false;
        var volume = Substitute.For<IVolume>();

        // when
        var act = async () =>
            await SharedTestContainers.AcquireLeaseAsync(
                "shared-test",
                leases,
                leaseDirectory: "relative/leases",
                gate,
                static _ => Task.FromResult(false),
                _ =>
                {
                    buildCalled = true;
                    return volume;
                },
                static (_, _, _) => Task.CompletedTask,
                static () => { },
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*absolute path*");
        buildCalled.Should().BeFalse();
        await volume.DidNotReceive().CreateAsync(Arg.Any<CancellationToken>());
        leases.Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_lease_volume_when_activity_registration_fails_and_preserve_primary_error()
    {
        // given
        var leases = new ConcurrentDictionary<string, IVolume>(StringComparer.Ordinal);
        using var gate = new SemaphoreSlim(1, 1);
        var volume = Substitute.For<IVolume>();
        volume.CreateAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        volume
            .DeleteAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("rm")));
        var exitRegistered = false;

        // when
        var act = async () =>
            await SharedTestContainers.AcquireLeaseAsync(
                "shared-test",
                leases,
                leaseDirectory: Path.GetTempPath(),
                gate,
                static _ => Task.FromResult(false),
                _ => volume,
                static (_, _, _) => Task.FromException(new IOException("gate locked")),
                () => exitRegistered = true,
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<IOException>().WithMessage("*gate locked*");
        await volume.Received(1).CreateAsync(Arg.Any<CancellationToken>());
        await volume.Received(1).DeleteAsync(Arg.Any<CancellationToken>());
        leases.Should().BeEmpty();
        exitRegistered.Should().BeFalse();
    }

    [Fact]
    public void should_release_leases_concurrently_while_dictionary_is_mutated()
    {
        // given — lease1 waits until lease2 starts deleting; sequential deletion would deadlock until timeout
        var leases = new ConcurrentDictionary<string, IVolume>(StringComparer.Ordinal);
        var lease2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease1 = Substitute.For<IVolume>();
        lease1.Name.Returns("lease-1");
        lease1
            .DeleteAsync(Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                // Mutate leases concurrently while release is running.
                leases["added-during-release"] = Substitute.For<IVolume>();
                await lease2Entered.Task.WaitAsync(call.Arg<CancellationToken>());
            });

        var lease2 = Substitute.For<IVolume>();
        lease2.Name.Returns("lease-2");
        lease2
            .DeleteAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                lease2Entered.TrySetResult();
                return Task.CompletedTask;
            });

        leases["c1"] = lease1;
        leases["c2"] = lease2;

        using var errors = new StringWriter();

        // when
        SharedTestContainers.ReleaseLeases(
            leases,
            leaseDirectory: null,
            timeout: TimeSpan.FromSeconds(5),
            sessionId: "session",
            errorWriter: errors
        );

        // then
        lease2Entered.Task.IsCompletedSuccessfully.Should().BeTrue();
        errors.ToString().Should().BeEmpty();
        _ = lease1.Received(1).DeleteAsync(Arg.Any<CancellationToken>());
        _ = lease2.Received(1).DeleteAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_recreate_lease_directory_when_removed_before_opening_gate()
    {
        var root = Path.Combine(Path.GetTempPath(), $"headless-lease-test-{Guid.NewGuid():N}");
        const string containerName = "shared-test";
        var containerDir = Path.Combine(root, containerName);
        var attempts = 0;

        try
        {
            await SharedTestContainers.RegisterActivityAsync(
                containerName,
                root,
                AbortToken,
                retryDelay: TimeSpan.Zero,
                maxAttempts: 5,
                beforeOpenGate: attempt =>
                {
                    attempts++;

                    if (attempt == 0 && Directory.Exists(containerDir))
                    {
                        Directory.Delete(containerDir, recursive: true);
                    }
                }
            );

            attempts.Should().Be(2);
            File.Exists(Path.Combine(containerDir, "gate")).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task should_dispose_private_container_even_when_ownership_release_throws()
    {
        Task? disposeTask = null;
        var ownership = Substitute.For<IAsyncDisposable>();
        var activeOwnership = ownership;
        var container = Substitute.For<IAsyncDisposable>();
        var activeContainer = container;
        var releaseFailure = new InvalidOperationException("lease close failed");

        var act = async () =>
            await SharedTestContainers.DisposeOwnedContainerAsync(
                ref disposeTask,
                () => Interlocked.Exchange(ref activeOwnership, null),
                shared: false,
                releasePrivateOwnership: _ => ValueTask.FromException(releaseFailure),
                takeContainer: () => Interlocked.Exchange(ref activeContainer, null)
            );

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(releaseFailure);

        // Repeated disposal after an already-completed failed disposal stays idempotent.
        await SharedTestContainers.DisposeOwnedContainerAsync(
            ref disposeTask,
            () => Interlocked.Exchange(ref activeOwnership, null),
            shared: false,
            releasePrivateOwnership: _ => ValueTask.FromException(releaseFailure),
            takeContainer: () => Interlocked.Exchange(ref activeContainer, null)
        );

        await container.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_throw_aggregate_exception_when_both_private_ownership_and_container_disposal_fail()
    {
        Task? disposeTask = null;
        var ownership = Substitute.For<IAsyncDisposable>();
        var activeOwnership = ownership;
        var container = Substitute.For<IAsyncDisposable>();
        var activeContainer = container;
        var releaseFailure = new InvalidOperationException("lease close failed");
        var containerFailure = new IOException("container dispose failed");
        container.DisposeAsync().Returns(ValueTask.FromException(containerFailure));

        var act = async () =>
            await SharedTestContainers.DisposeOwnedContainerAsync(
                ref disposeTask,
                () => Interlocked.Exchange(ref activeOwnership, null),
                shared: false,
                releasePrivateOwnership: _ => ValueTask.FromException(releaseFailure),
                takeContainer: () => Interlocked.Exchange(ref activeContainer, null)
            );

        var aggregate = (await act.Should().ThrowExactlyAsync<AggregateException>()).Which;
        aggregate.InnerExceptions.Should().Equal(releaseFailure, containerFailure);
    }

    [Fact]
    public async Task should_keep_container_available_during_shared_ownership_disposal_and_not_dispose_shared_container()
    {
        Task? disposeTask = null;
        var container = Substitute.For<IAsyncDisposable>();
        var activeContainer = container;
        var containerVisibleDuringOwnershipDispose = false;
        var ownership = Substitute.For<IAsyncDisposable>();
        var activeOwnership = ownership;
        ownership
            .DisposeAsync()
            .Returns(_ =>
            {
                containerVisibleDuringOwnershipDispose = activeContainer is not null;
                return ValueTask.CompletedTask;
            });

        await SharedTestContainers.DisposeOwnedContainerAsync(
            ref disposeTask,
            () => Interlocked.Exchange(ref activeOwnership, null),
            shared: true,
            releasePrivateOwnership: static _ => ValueTask.FromException(new InvalidOperationException("unused")),
            takeContainer: () => Interlocked.Exchange(ref activeContainer, null)
        );

        containerVisibleDuringOwnershipDispose.Should().BeTrue();
        activeContainer.Should().BeNull();
        await ownership.Received(1).DisposeAsync();
        await container.DidNotReceive().DisposeAsync();
    }

    [Fact]
    public async Task should_keep_shared_container_available_when_concurrent_dispose_runs_during_ownership_disposal()
    {
        Task? disposeTask = null;
        var container = Substitute.For<IAsyncDisposable>();
        var activeContainer = container;
        var ownershipStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishOwnership = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var containerVisibleAfterResume = false;
        var ownership = Substitute.For<IAsyncDisposable>();
        var activeOwnership = ownership;

        async ValueTask DisposeOwnershipAsync()
        {
            ownershipStarted.TrySetResult();
            await finishOwnership.Task.ConfigureAwait(false);
            containerVisibleAfterResume = Volatile.Read(ref activeContainer) is not null;
        }

        ownership.DisposeAsync().Returns(_ => DisposeOwnershipAsync());

        var firstDispose = SharedTestContainers
            .DisposeOwnedContainerAsync(
                ref disposeTask,
                () => Interlocked.Exchange(ref activeOwnership, null),
                shared: true,
                releasePrivateOwnership: static _ => ValueTask.FromException(new InvalidOperationException("unused")),
                takeContainer: () => Interlocked.Exchange(ref activeContainer, null)
            )
            .AsTask();

        await ownershipStarted.Task.WaitAsync(AbortToken);

        var secondDispose = SharedTestContainers
            .DisposeOwnedContainerAsync(
                ref disposeTask,
                () => Interlocked.Exchange(ref activeOwnership, null),
                shared: true,
                releasePrivateOwnership: static _ => ValueTask.FromException(new InvalidOperationException("unused")),
                takeContainer: () => Interlocked.Exchange(ref activeContainer, null)
            )
            .AsTask();

        secondDispose.IsCompleted.Should().BeFalse();
        Volatile.Read(ref activeContainer).Should().BeSameAs(container);

        finishOwnership.SetResult();
        await Task.WhenAll(firstDispose, secondDispose);

        containerVisibleAfterResume.Should().BeTrue();
        activeContainer.Should().BeNull();
        await ownership.Received(1).DisposeAsync();
        await container.DidNotReceive().DisposeAsync();
    }

    [Fact]
    public async Task should_wait_for_private_ownership_release_before_disposing_container_under_concurrent_dispose()
    {
        Task? disposeTask = null;
        var container = Substitute.For<IAsyncDisposable>();
        var activeContainer = container;
        var releaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownership = Substitute.For<IAsyncDisposable>();
        var activeOwnership = ownership;

        var firstDispose = SharedTestContainers
            .DisposeOwnedContainerAsync(
                ref disposeTask,
                () => Interlocked.Exchange(ref activeOwnership, null),
                shared: false,
                releasePrivateOwnership: async _ =>
                {
                    releaseStarted.TrySetResult();
                    await finishRelease.Task.ConfigureAwait(false);
                },
                takeContainer: () => Interlocked.Exchange(ref activeContainer, null)
            )
            .AsTask();

        await releaseStarted.Task.WaitAsync(AbortToken);

        var secondDispose = SharedTestContainers
            .DisposeOwnedContainerAsync(
                ref disposeTask,
                () => Interlocked.Exchange(ref activeOwnership, null),
                shared: false,
                releasePrivateOwnership: static _ => ValueTask.CompletedTask,
                takeContainer: () => Interlocked.Exchange(ref activeContainer, null)
            )
            .AsTask();

        secondDispose.IsCompleted.Should().BeFalse();
        Volatile.Read(ref activeContainer).Should().BeSameAs(container);
        await container.DidNotReceive().DisposeAsync();

        finishRelease.SetResult();
        await Task.WhenAll(firstDispose, secondDispose);

        activeContainer.Should().BeNull();
        await container.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_surface_callers_cancellation_token_when_redis_cluster_formation_wait_is_cancelled()
    {
        using var cts = new CancellationTokenSource();

        var act = () =>
            HeadlessRedisClusterFixture.WaitUntilFormedCoreAsync(
                isFormed: ct =>
                {
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(false);
                },
                timeout: TimeSpan.FromSeconds(30),
                pollInterval: TimeSpan.FromMilliseconds(10),
                cancellationToken: cts.Token
            );

        var thrown = await act.Should().ThrowAsync<OperationCanceledException>();
        thrown.Which.CancellationToken.Should().Be(cts.Token);
    }

    private static DockerImageNotFoundException _MissingImage()
    {
        return new DockerImageNotFoundException(HttpStatusCode.NotFound, "No such image");
    }
}
