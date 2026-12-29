// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Hosting.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

#pragma warning disable CA2025 // False positive: every act is awaited before its host or factory is disposed.

namespace Tests.Testing;

public sealed class HostCompositionValidatorTests : TestBase
{
    [Fact]
    public async Task should_throw_when_a_required_service_is_missing()
    {
        // given
        using var host = _Build(services => services.RequireRegisteredService<IClock>("the sample", "Register one."));

        // when
        var act = () => HostCompositionValidator.ValidateAsync(host, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<MissingRequiredServiceException>();
    }

    [Fact]
    public async Task should_pass_when_the_composition_is_complete()
    {
        // given
        using var host = _Build(services =>
        {
            services.RequireRegisteredService<IClock>("the sample", "Register one.");
            services.AddSingleton<IClock, Clock>();
        });

        // when
        var act = () => HostCompositionValidator.ValidateAsync(host.Services, cancellationToken: AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_fail_on_invalid_options_before_any_startup_validator_runs()
    {
        // given
        var validator = new FailingValidator("never reached");
        using var host = _Build(services =>
        {
            services
                .AddOptions<SampleOptions>()
                .Validate(static o => o.Name is not null, "Name is required.")
                .ValidateOnStart();
            services.AddStartupValidator(_ => validator);
        });

        // when
        var act = () => HostCompositionValidator.ValidateAsync(host, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<OptionsValidationException>().WithMessage("*Name is required.*");
        validator.Calls.Should().Be(0);
    }

    [Fact]
    public async Task should_rethrow_a_single_validator_failure_unwrapped()
    {
        // given
        using var host = _Build(services => services.AddStartupValidator(_ => new FailingValidator("only")));

        // when
        var act = () => HostCompositionValidator.ValidateAsync(host, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<NotSupportedException>().WithMessage("only");
    }

    [Fact]
    public async Task should_report_every_failing_validator()
    {
        // given
        using var host = _Build(services =>
        {
            services.AddStartupValidator(_ => new FailingValidator("first"));
            services.AddStartupValidator(_ => new FailingValidator("second"));
        });

        // when
        var act = () => HostCompositionValidator.ValidateAsync(host, cancellationToken: AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<StartupValidationException>();
        thrown.Which.InnerExceptions.Select(static e => e.Message).Should().Equal("first", "second");
    }

    [Fact]
    public async Task should_resolve_only_the_named_roots_of_a_partial_graph_and_dispose_the_scope()
    {
        // given
        var tracker = new DisposalTracker();
        using var host = _Build(services =>
        {
            services.AddScoped(_ => new ScopedDisposable(tracker));
            services.AddScoped<Reader>();
            services.AddSingleton<IClock, Clock>();
            services.AddScoped<BrokenHandler>();
        });

        // when
        var act = () =>
            HostCompositionValidator.ValidateAsync(
                host,
                [typeof(ScopedDisposable), typeof(Reader)],
                cancellationToken: AbortToken
            );

        // then
        await act.Should().NotThrowAsync();
        tracker.Disposed.Should().Be(1);
    }

    [Fact]
    public async Task should_fail_when_a_named_root_loses_a_dependency_and_still_dispose_the_scope()
    {
        // given
        var tracker = new DisposalTracker();
        using var host = _Build(services =>
        {
            services.AddScoped(_ => new ScopedDisposable(tracker));
            services.AddScoped<Reader>();
        });

        // when
        var act = () =>
            HostCompositionValidator.ValidateAsync(
                host,
                [typeof(ScopedDisposable), typeof(Reader)],
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{nameof(IClock)}*");
        tracker.Disposed.Should().Be(1);
    }

    [Fact]
    public async Task should_run_the_scope_callback_in_the_temporary_scope()
    {
        // given
        var tracker = new DisposalTracker();
        using var host = _Build(services => services.AddScoped(_ => new ScopedDisposable(tracker)));
        var resolved = false;

        // when
        await HostCompositionValidator.ValidateAsync(
            host,
            validateScope: async (scope, _) =>
            {
                await Task.Yield();
                resolved = scope.GetService<ScopedDisposable>() is not null;
            },
            cancellationToken: AbortToken
        );

        // then
        resolved.Should().BeTrue();
        tracker.Disposed.Should().Be(1);
    }

    [Fact]
    public async Task should_start_no_hosted_service_and_probe_no_resource()
    {
        // given
        var worker = new RecordingWorker();
        var provisioner = new RecordingProvisioner();
        using var host = _Build(services =>
        {
            services.AddSingleton<IHostedService>(worker);
            services.AddResourceProvisioner(_ => provisioner);
        });

        // when
        await HostCompositionValidator.ValidateAsync(host, cancellationToken: AbortToken);

        // then
        worker.Started.Should().BeFalse();
        provisioner.Calls.Should().Be(0);
    }

    [Fact]
    public async Task should_build_validate_and_dispose_the_host_of_a_host_builder()
    {
        // given
        var worker = new RecordingWorker();
        var tracker = new DisposalTracker();
        var builder = new HostBuilder().ConfigureServices(services =>
        {
            services.AddSingleton<IHostedService>(worker);
            services.AddSingleton(_ => new ScopedDisposable(tracker));
        });

        // when
        await HostCompositionValidator.ValidateAsync(
            builder,
            validateScope: static (scope, _) =>
            {
                scope.GetRequiredService<ScopedDisposable>();

                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        worker.Started.Should().BeFalse();
        tracker.Disposed.Should().Be(1);
    }

    [Fact]
    public async Task should_surface_an_asynchronous_failure_of_the_scope_callback()
    {
        // given
        using var host = _Build(static _ => { });

        // when
        var act = () =>
            HostCompositionValidator.ValidateAsync(
                host,
                validateScope: static async (_, _) =>
                {
                    await Task.Yield();

                    throw new NotSupportedException("late");
                },
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("late");
    }

    [Fact]
    public async Task should_report_the_failures_of_every_options_validator()
    {
        // given
        using var host = _Build(services =>
        {
            services.AddOptions<SampleOptions>().Validate(static _ => false, "First.").ValidateOnStart();
            services.AddOptions<SampleOptions>("other").Validate(static _ => false, "Other.").ValidateOnStart();
            services.AddSingleton<IAsyncStartupValidator>(new FailingOptionsStartupValidator());
        });

        // when
        var act = () => HostCompositionValidator.ValidateAsync(host, cancellationToken: AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<AggregateException>();
        thrown.Which.InnerExceptions.Should().HaveCount(3).And.AllBeOfType<OptionsValidationException>();
    }

    [Fact]
    public async Task should_keep_collected_options_failures_when_a_later_validator_breaks()
    {
        // given
        using var host = _Build(services =>
        {
            services.AddOptions<SampleOptions>().Validate(static _ => false, "First.").ValidateOnStart();
            services.AddSingleton<IAsyncStartupValidator>(new BrokenStartupValidator());
        });

        // when
        var act = () => HostCompositionValidator.ValidateAsync(host, cancellationToken: AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<AggregateException>();
        thrown
            .Which.InnerExceptions.Select(static inner => inner.GetType())
            .Should()
            .Equal(typeof(OptionsValidationException), typeof(NotSupportedException));
    }

    [Fact]
    public async Task should_stop_before_any_check_when_already_cancelled()
    {
        // given
        using var host = _Build(static _ => { });
        using var source = new CancellationTokenSource();
        await source.CancelAsync();
        var called = false;

        // when
        var act = () =>
            HostCompositionValidator.ValidateAsync(
                host,
                validateScope: (_, _) =>
                {
                    called = true;

                    return Task.CompletedTask;
                },
                cancellationToken: source.Token
            );

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        called.Should().BeFalse();
    }

    [Fact]
    public async Task should_give_the_scope_callback_the_token_and_the_scope_of_the_named_roots()
    {
        // given
        var tracker = new DisposalTracker();
        using var host = _Build(services => services.AddScoped(_ => new AsyncOnlyDisposable(tracker)));
        using var source = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        object? resolved = null;
        var token = CancellationToken.None;

        // when
        await HostCompositionValidator.ValidateAsync(
            host,
            [typeof(AsyncOnlyDisposable)],
            (scope, cancellationToken) =>
            {
                resolved = scope.GetRequiredService<AsyncOnlyDisposable>();
                token = cancellationToken;

                return Task.CompletedTask;
            },
            source.Token
        );

        // then
        resolved.Should().NotBeNull();
        token.Should().Be(source.Token);
        tracker.Disposed.Should().Be(1);
    }

    [Fact]
    public async Task should_run_no_further_options_validator_after_cancellation()
    {
        // given
        using var source = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var next = new RecordingOptionsStartupValidator();
        using var host = _Build(services =>
        {
            services.AddSingleton<IAsyncStartupValidator>(new CancellingStartupValidator(source));
            services.AddSingleton<IAsyncStartupValidator>(next);
        });

        // when
        var act = () => HostCompositionValidator.ValidateAsync(host, cancellationToken: source.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        next.Calls.Should().Be(0);
    }

    [Fact]
    public async Task should_reject_a_null_scoped_service_type_before_any_check()
    {
        // given
        var validator = new FailingValidator("never reached");
        using var host = _Build(services => services.AddStartupValidator(_ => validator));

        // when
        var act = () =>
            HostCompositionValidator.ValidateAsync(host, [typeof(IClock), null!], cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("scopedServiceTypes");
        validator.Calls.Should().Be(0);
    }

    [Fact]
    public async Task should_not_build_the_host_when_a_scoped_service_type_is_null()
    {
        // given
        var built = false;
        var builder = new HostBuilder().ConfigureServices(_ => built = true);

        // when
        var act = () => HostCompositionValidator.ValidateAsync(builder, [null!], cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("scopedServiceTypes");
        built.Should().BeFalse();
    }

    private static IHost _Build(Action<IServiceCollection> configure)
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = "Production" }
        );
        configure(builder.Services);

        return builder.Build();
    }

    private interface IClock;

    private sealed class Clock : IClock;

    private sealed class Reader(IClock clock)
    {
        public IClock Clock { get; } = clock;
    }

    private interface IMissing;

    private sealed class BrokenHandler(IMissing missing)
    {
        public IMissing Missing { get; } = missing;
    }

    private sealed class SampleOptions
    {
        public string? Name { get; set; }
    }

    private sealed class DisposalTracker
    {
        public int Disposed { get; set; }
    }

    private sealed class ScopedDisposable(DisposalTracker tracker) : IDisposable
    {
        public void Dispose() => tracker.Disposed++;
    }

    private sealed class FailingOptionsStartupValidator : IAsyncStartupValidator
    {
        public Task ValidateAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromException(new OptionsValidationException("custom", typeof(SampleOptions), ["Second."]));
        }
    }

    private sealed class BrokenStartupValidator : IAsyncStartupValidator
    {
        public Task ValidateAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromException(new NotSupportedException("broken"));
        }
    }

    private sealed class CancellingStartupValidator(CancellationTokenSource source) : IAsyncStartupValidator
    {
        public Task ValidateAsync(CancellationToken cancellationToken = default) => source.CancelAsync();
    }

    private sealed class RecordingOptionsStartupValidator : IAsyncStartupValidator
    {
        public int Calls { get; private set; }

        public Task ValidateAsync(CancellationToken cancellationToken = default)
        {
            Calls++;

            return Task.CompletedTask;
        }
    }

    private sealed class AsyncOnlyDisposable(DisposalTracker tracker) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            tracker.Disposed++;

            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingValidator(string message) : IHeadlessStartupValidator
    {
        public int Calls { get; private set; }

        public Task ValidateAsync(CancellationToken cancellationToken)
        {
            Calls++;

            throw new NotSupportedException(message);
        }
    }

    private sealed class RecordingWorker : IHostedService
    {
        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingProvisioner : IResourceProvisioner
    {
        public int Calls { get; private set; }

        public string Kind => "Sample";

        public string Name => "sample";

        public ResourceStartupCheck StartupCheck => ResourceStartupCheck.FailStart;

        public Task ProvisionAsync(CancellationToken cancellationToken) => _Record();

        public Task VerifyAsync(CancellationToken cancellationToken) => _Record();

        public Task PurgeAsync(CancellationToken cancellationToken) => _Record();

        public Task DeleteAsync(CancellationToken cancellationToken) => _Record();

        public Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<KeyValuePair<string, string>>>([]);

        private Task _Record()
        {
            Calls++;

            return Task.CompletedTask;
        }
    }
}
