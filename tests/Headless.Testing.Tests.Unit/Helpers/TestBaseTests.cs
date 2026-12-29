// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests.Helpers;

public sealed class TestBaseTests : TestBase
{
    [Fact]
    public async Task should_run_derived_dispose_async_core_only_once_on_double_dispose()
    {
        await using var sut = new _CountingTest();

        await sut.DisposeAsync();
        await sut.DisposeAsync();

        sut.CoreDisposeCalls.Should().Be(1);
        sut.HasLoggerFactory.Should().BeFalse();
        sut.HasLoggerProvider.Should().BeFalse();
    }

    [Fact]
    public async Task should_dispose_logging_resources_even_when_derived_dispose_throws_or_omits_base()
    {
        var throwing = new _ThrowingDisposeTest();
        var act = async () => await throwing.DisposeAsync();

        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("derived teardown failed");
        throwing.HasLoggerFactory.Should().BeFalse();
        throwing.HasLoggerProvider.Should().BeFalse();

        var omitting = new _OmittingBaseDisposeTest();
        await omitting.DisposeAsync();
        omitting.HasLoggerFactory.Should().BeFalse();
        omitting.HasLoggerProvider.Should().BeFalse();
    }

    private sealed class _CountingTest : TestBase
    {
        public int CoreDisposeCalls { get; private set; }

        public bool HasLoggerFactory => LoggerFactory is not null;

        public bool HasLoggerProvider => LoggerProvider is not null;

        protected override async ValueTask DisposeAsyncCore()
        {
            CoreDisposeCalls++;
            await base.DisposeAsyncCore();
        }
    }

    private sealed class _ThrowingDisposeTest : TestBase
    {
        public bool HasLoggerFactory => LoggerFactory is not null;

        public bool HasLoggerProvider => LoggerProvider is not null;

#pragma warning disable CA2215 // Deliberately throws before calling base.DisposeAsyncCore() to verify TestBase still disposes logging resources.
        protected override ValueTask DisposeAsyncCore()
        {
            throw new InvalidOperationException("derived teardown failed");
        }
#pragma warning restore CA2215
    }

    private sealed class _OmittingBaseDisposeTest : TestBase
    {
        public bool HasLoggerFactory => LoggerFactory is not null;

        public bool HasLoggerProvider => LoggerProvider is not null;

#pragma warning disable CA2215 // Deliberately omits base.DisposeAsyncCore() to verify TestBase still disposes logging resources.
        protected override ValueTask DisposeAsyncCore()
        {
            return ValueTask.CompletedTask;
        }
#pragma warning restore CA2215
    }
}
