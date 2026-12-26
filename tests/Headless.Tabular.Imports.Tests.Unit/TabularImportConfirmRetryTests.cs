// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection;
using System.Text;
using Headless.Blobs;
using Headless.Tabular;
using Headless.Tabular.Storage;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>A confirm that fails while it settles the run leaves a run that the next attempt can finish.</summary>
public sealed class TabularImportConfirmRetryTests : TestBase
{
    private readonly InMemoryTestBlobStorage _blobs = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero));
    private readonly FailingStoreCalls _failures = new();

    [Fact]
    public async Task should_complete_on_retry_when_recording_the_completion_fails()
    {
        // given
        await using var provider = _CreateProvider();
        var pipeline = provider.GetRequiredService<ITabularImportPipeline>();
        var staged = await _StageAsync(pipeline);
        _failures.FailOnce(nameof(ITabularImportStore.CompleteConfirmAsync));
        await FluentActions.Awaiting(() => _ConfirmAsync(pipeline, staged)).Should().ThrowAsync<TimeoutException>();
        (await _blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeTrue();

        // when
        _ExpireLease();
        var run = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);

        // then
        run.Status.Should().Be(TabularImportStatus.Completed);
        run.BlobDeleted.Should().BeTrue();
        run.Progress.CommittedTotalCount.Should().Be(1);
        (await _blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeFalse();
        await _ShouldBeStoredAsync(provider, run);
    }

    [Fact]
    public async Task should_stay_completed_and_delete_the_blob_on_redelivery_when_the_first_delete_fails()
    {
        // given
        await using var provider = _CreateProvider();
        var pipeline = provider.GetRequiredService<ITabularImportPipeline>();
        var staged = await _StageAsync(pipeline);
        _blobs.FailDeletes = true;
        var confirmed = await _ConfirmAsync(pipeline, staged);
        confirmed.Run.Status.Should().Be(TabularImportStatus.Completed);
        confirmed.Run.BlobDeleted.Should().BeFalse();

        // when
        _blobs.FailDeletes = false;
        var run = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);

        // then
        run.Status.Should().Be(TabularImportStatus.Completed);
        run.BlobDeleted.Should().BeTrue();
        (await _blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeFalse();
        await _ShouldBeStoredAsync(provider, run);
    }

    [Fact]
    public async Task should_surface_a_retryable_failure_until_the_failed_run_is_recorded()
    {
        // given
        await using var provider = _CreateProvider();
        var pipeline = provider.GetRequiredService<ITabularImportPipeline>();
        var policy = new TabularImportConfirmFailurePolicy().Build();
        var staged = await _StageAsync(pipeline);
        await _blobs.DeleteAsync(staged.StagedBlob, AbortToken);
        _failures.FailOnce(nameof(ITabularImportStore.FailConfirmAsync));

        // when
        var first = await FluentActions
            .Awaiting(() => _ConfirmAsync(pipeline, staged))
            .Should()
            .ThrowAsync<TimeoutException>();
        var unrecorded = await provider
            .GetRequiredService<ITabularImportInspector>()
            .GetAsync(staged.ImportId, AbortToken);
        _ExpireLease();
        var second = await pipeline
            .Awaiting(x => x.ExecuteConfirmAsync(staged.ImportId, AbortToken).AsTask())
            .Should()
            .ThrowAsync<TabularException>();

        // then
        policy.ShouldFail(first.Which).Should().BeFalse();
        unrecorded!.Status.Should().Be(TabularImportStatus.Confirming);
        second.Which.Code.Should().Be(TabularImportsErrors.Codes.TabularImportBlobMissing);
        policy.ShouldFail(second.Which).Should().BeTrue();
        var recorded = await provider
            .GetRequiredService<ITabularImportInspector>()
            .GetAsync(staged.ImportId, AbortToken);
        recorded!.Status.Should().Be(TabularImportStatus.Failed);
        recorded.FailureCode.Should().Be(TabularImportsErrors.Codes.TabularImportBlobMissing);
    }

    private ServiceProvider _CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton<IBlobStorage>(_blobs);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(options =>
            {
                options.SweepInterval = null;
                options.DeleteStagedBlobOnComplete = true;
            });
            tabular.AddImportHandler<CodeHandler, string>("codes");
        });

        var inner = services.Single(static x => x.ServiceType == typeof(ITabularImportStore));
        services.Replace(
            ServiceDescriptor.Singleton(sp =>
                FailingStore.Wrap(
                    (ITabularImportStore)ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!),
                    _failures
                )
            )
        );

        return services.BuildServiceProvider();
    }

    private async Task<TabularImportRun> _StageAsync(ITabularImportPipeline pipeline)
    {
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("code\nA-1\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "codes",
                Format = TabularFormat.Csv,
                FileName = "codes.csv",
                Content = content,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        return staged;
    }

    private Task<TabularImportConfirmResult> _ConfirmAsync(ITabularImportPipeline pipeline, TabularImportRun staged) =>
        pipeline
            .ConfirmAsync(
                staged.ImportId,
                new TabularImportConfirmRequest { ExpectedContentSha256 = staged.ContentSha256 },
                AbortToken
            )
            .AsTask();

    private void _ExpireLease() =>
        _time.Advance(new TabularImportsOptions().ConfirmLeaseDuration + TimeSpan.FromSeconds(1));

    private async Task _ShouldBeStoredAsync(IServiceProvider provider, TabularImportRun run)
    {
        var stored = await provider.GetRequiredService<ITabularImportInspector>().GetAsync(run.ImportId, AbortToken);
        stored!.Status.Should().Be(run.Status);
        stored.BlobDeleted.Should().Be(run.BlobDeleted);
    }

    internal sealed class FailingStoreCalls
    {
        private string? _method;

        public void FailOnce(string method) => _method = method;

        public void ThrowIfFailing(string method)
        {
            if (string.Equals(_method, method, StringComparison.Ordinal))
            {
                _method = null;
                throw new TimeoutException("Simulated store outage.");
            }
        }
    }

#pragma warning disable CA1852 // False positive: DispatchProxy.Create derives a type from this class at run time.
    internal class FailingStore : DispatchProxy
#pragma warning restore CA1852
    {
        private ITabularImportStore _inner = null!;
        private FailingStoreCalls _failures = null!;

        public static ITabularImportStore Wrap(ITabularImportStore inner, FailingStoreCalls failures)
        {
            var proxy = Create<ITabularImportStore, FailingStore>();
            var typed = (FailingStore)(object)proxy;
            typed._inner = inner;
            typed._failures = failures;

            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            _failures.ThrowIfFailing(targetMethod!.Name);

            return targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
        }
    }

    private sealed class CodeHandler : ITabularImportHandler<string>
    {
        public string ImportType => "codes";

        public ValueTask<TabularImportValidationResult<string>> ParseAndValidateAsync(
            TabularRow row,
            CultureInfo culture,
            CancellationToken cancellationToken
        )
        {
            var code = row.GetString("code")!;

            return ValueTask.FromResult(TabularImportValidationResult<string>.Valid(code, code));
        }

        public ValueTask<IReadOnlyDictionary<string, TabularRowOutcome>> ClassifyBatchAsync(
            IReadOnlyList<TabularImportRowMatch<string>> rows,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult<IReadOnlyDictionary<string, TabularRowOutcome>>(
                rows.ToDictionary(static x => x.MatchKey, static _ => TabularRowOutcome.New, StringComparer.Ordinal)
            );

        public ValueTask CommitChunkAsync(TabularImportChunk<string> chunk, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
