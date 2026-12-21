// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Encryption;
using Headless.Hosting;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class LookupKeyRetirementGuardTests : TestBase
{
    private const string _Scope = "charity-a";
    private static readonly TimeSpan _CacheDuration = TimeSpan.FromHours(1);

    private readonly FakeTimeProvider _clock = new(
        DateTimeOffset.Parse("2026-10-30T00:00:00Z", CultureInfo.InvariantCulture)
    );
    private readonly InMemoryDataKeyStore _store;
    private readonly RecordingGuard _first = new();
    private readonly RecordingGuard _second = new();

    public LookupKeyRetirementGuardTests() => _store = new(_clock);

    [Fact]
    public async Task should_refuse_and_report_deadline_before_cache_duration_elapses_after_rotation()
    {
        // given
        using var host = _Host();
        await host.Manager.EnsureAsync(_Scope, AbortToken);
        var rotatedAt = _clock.GetUtcNow();
        await host.Manager.RotateAsync(_Scope, DataKeyKind.Lookup, AbortToken);
        var expectedDeadline = rotatedAt + _CacheDuration;
        _clock.Advance(TimeSpan.FromMinutes(59));

        // when
        var retireAt59Minutes = () => host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken);

        // then
        var refused = (await retireAt59Minutes.Should().ThrowAsync<LookupKeyRetirementTooEarlyException>()).Which;
        refused.Scope.Should().Be(_Scope);
        refused.Version.Should().Be(1);
        refused.EarliestRetryAt.Should().Be(expectedDeadline);
        refused.EarliestRetryAt.Offset.Should().Be(TimeSpan.Zero);
        _store.Snapshot().Should().Contain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
        _first.Counted.Should().BeEmpty();
        _first.Retired.Should().BeEmpty();

        // Still refused one tick before the deadline.
        _clock.SetUtcNow(expectedDeadline - TimeSpan.FromTicks(1));
        var retireJustBefore = () => host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken);
        await retireJustBefore.Should().ThrowAsync<LookupKeyRetirementTooEarlyException>();
        _store.Snapshot().Should().Contain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);

        // At the exact deadline, an unused superseded version retires cleanly.
        _clock.SetUtcNow(expectedDeadline);
        (await host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken)).Should().BeTrue();
        _store.Snapshot().Should().NotContain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
        _first.Retired.Should().Equal((_Scope, 1));
        _second.Retired.Should().Equal((_Scope, 1));
    }

    [Fact]
    public async Task should_use_the_superseding_versions_creation_time_across_multiple_rotations()
    {
        // given
        using var host = _Host();
        await host.Manager.EnsureAsync(_Scope, AbortToken);
        var v2CreatedAt = _clock.GetUtcNow();
        await host.Manager.RotateAsync(_Scope, DataKeyKind.Lookup, AbortToken);

        _clock.Advance(_CacheDuration);
        var v3CreatedAt = _clock.GetUtcNow();
        await host.Manager.RotateAsync(_Scope, DataKeyKind.Lookup, AbortToken);

        // when: v1's superseding version (v2) has aged out, while v2's superseding version (v3) is still fresh
        var retireV1 = await host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken);
        var retireV2 = () => host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 2, AbortToken);

        // then
        retireV1.Should().BeTrue();
        var refused = (await retireV2.Should().ThrowAsync<LookupKeyRetirementTooEarlyException>()).Which;
        refused.Version.Should().Be(2);
        refused.EarliestRetryAt.Should().Be(v3CreatedAt + _CacheDuration);
        v2CreatedAt.Should().BeBefore(v3CreatedAt);
    }

    [Fact]
    public async Task should_exit_1_and_report_deadline_when_keys_retire_runs_before_cache_window_elapses()
    {
        // given
        using var host = _Host();
        await _RotateLookupAsync(host, advancePastCacheWindow: false);
        var expectedDeadline = _clock.GetUtcNow() + _CacheDuration;
        _clock.Advance(TimeSpan.FromMinutes(30));

        // when
        var run = await _RunKeysAsync(host, "retire", "--scope", _Scope, "--version", "1");

        // then
        run.ExitCode.Should().Be(1);
        run.Output.Should().BeEmpty();
        run.Error.Should()
            .Contain("cannot be retired before")
            .And.Contain(expectedDeadline.ToString("O", CultureInfo.InvariantCulture));
        _store.Snapshot().Should().Contain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
    }

    [Fact]
    public async Task should_show_earliest_retirement_time_in_keys_list_while_cache_window_is_open()
    {
        // given
        using var hostWithGuards = _Host();
        await _RotateLookupAsync(hostWithGuards, advancePastCacheWindow: false);
        var expectedDeadline = _clock.GetUtcNow() + _CacheDuration;
        var deadlineText = expectedDeadline.ToString("O", CultureInfo.InvariantCulture);

        // when: before the cache window elapses, listings report the deadline whether blocking rows exist or not
        _first.Blocking = 3;
        var beforeWithBlocking = await _RunKeysAsync(hostWithGuards, "list", "--scope", _Scope);
        _first.Blocking = 0;
        var beforeWithGuards = await _RunKeysAsync(hostWithGuards, "list", "--scope", _Scope);
        using var hostWithoutGuards = _Host(withGuards: false);
        var beforeWithoutGuards = await _RunKeysAsync(hostWithoutGuards, "list", "--scope", _Scope);

        _clock.SetUtcNow(expectedDeadline);
        var atDeadlineWithGuards = await _RunKeysAsync(hostWithGuards, "list", "--scope", _Scope);

        // then
        beforeWithBlocking.ExitCode.Should().Be(0);
        beforeWithBlocking
            .Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Should()
            .Contain(l =>
                l.StartsWith("Lookup  1  Old", StringComparison.Ordinal)
                && l.EndsWith($"Used by 3 stored index(es); can retire at {deadlineText}.", StringComparison.Ordinal)
            );

        beforeWithGuards.ExitCode.Should().Be(0);
        beforeWithGuards
            .Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Should()
            .Contain(l =>
                l.StartsWith("Lookup  1  Old", StringComparison.Ordinal)
                && l.EndsWith($"Unused; can retire at {deadlineText}.", StringComparison.Ordinal)
            );

        beforeWithoutGuards.ExitCode.Should().Be(0);
        beforeWithoutGuards
            .Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Should()
            .Contain(l =>
                l.StartsWith("Lookup  1  Old", StringComparison.Ordinal)
                && l.EndsWith($"Can retire at {deadlineText}.", StringComparison.Ordinal)
            );

        atDeadlineWithGuards.ExitCode.Should().Be(0);
        atDeadlineWithGuards
            .Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Should()
            .Contain(l =>
                l.StartsWith("Lookup  1  Old", StringComparison.Ordinal)
                && l.EndsWith("Unused; can be retired.", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_enforce_the_cache_window_against_the_store_clock_when_the_host_clock_is_skewed()
    {
        // given: the host clock is 24 hours ahead of the store clock
        var fastHostClock = new FakeTimeProvider(_clock.GetUtcNow() + TimeSpan.FromHours(24));
        using var host = new EncryptionTestHost(_store, clock: fastHostClock);
        await host.Manager.EnsureAsync(_Scope, AbortToken);
        var rotatedAt = _clock.GetUtcNow();
        await host.Manager.RotateAsync(_Scope, DataKeyKind.Lookup, AbortToken);

        // when
        var retire = () => host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken);

        // then: the store clock still refuses the retirement despite the fast host clock
        var refused = (await retire.Should().ThrowAsync<LookupKeyRetirementTooEarlyException>()).Which;
        refused.EarliestRetryAt.Should().Be(rotatedAt + _CacheDuration);
        _store.Snapshot().Should().Contain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
    }

    [Fact]
    public async Task should_refuse_without_notifying_guards_when_atomic_delete_reports_too_early()
    {
        // given: the pre-check observes the deadline, then the store's atomic delete reports TooEarly (for example,
        // after a store clock step-back between the pre-check and the delete)
        var start = DateTimeOffset.Parse("2026-10-30T00:00:00Z", CultureInfo.InvariantCulture);
        var storeClock = new SettableTimeProvider(start);
        var store = new InMemoryDataKeyStore(storeClock);
        var guard = new RecordingGuard();
        using var host = new EncryptionTestHost(store, configureServices: services =>
            services.AddScoped<ILookupKeyRetirementGuard>(_ => guard)
        );
        await host.Manager.EnsureAsync(_Scope, AbortToken);
        await host.Manager.RotateAsync(_Scope, DataKeyKind.Lookup, AbortToken);
        var deadline = start + _CacheDuration;
        storeClock.UtcNow = deadline;
        guard.OnCounted = () => storeClock.UtcNow = deadline - TimeSpan.FromSeconds(1);

        // when
        var retire = () => host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken);

        // then
        var refused = (await retire.Should().ThrowAsync<LookupKeyRetirementTooEarlyException>()).Which;
        refused.EarliestRetryAt.Should().Be(deadline);
        store.Snapshot().Should().Contain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
        guard.Retired.Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_and_keep_the_version_while_any_guard_counts_rows_on_it()
    {
        // given
        using var host = _Host();
        await _RotateLookupAsync(host);
        _first.Blocking = 2;
        _second.Blocking = 3;

        // when
        var retire = () => host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken);

        // then
        var refused = (await retire.Should().ThrowAsync<LookupKeyInUseException>()).Which;
        refused.BlockingCount.Should().Be(5);
        refused.Version.Should().Be(1);
        refused.Scope.Should().Be(_Scope);
        _store.Snapshot().Should().Contain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
        _first.Retired.Should().BeEmpty();
        _first.Counted.Should().Equal((_Scope, 1));
    }

    [Fact]
    public async Task should_delete_the_version_then_tell_every_guard_when_no_rows_use_it()
    {
        // given
        using var host = _Host();
        await _RotateLookupAsync(host);

        // when
        var retired = await host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken);

        // then
        retired.Should().BeTrue();
        _store.Snapshot().Should().NotContain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
        _first.Retired.Should().Equal((_Scope, 1));
        _second.Retired.Should().Equal((_Scope, 1));
    }

    [Fact]
    public async Task should_tell_every_guard_and_then_report_the_failures_when_a_cleanup_throws()
    {
        // given
        using var host = _Host();
        await _RotateLookupAsync(host);
        _first.CleanupFailure = new InvalidOperationException("clean-up failed");

        // when
        var retire = () => host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken);

        // then
        var failure = (await retire.Should().ThrowAsync<AggregateException>()).Which;
        failure.InnerExceptions.Should().ContainSingle().Which.Message.Should().Be("clean-up failed");
        _second.Retired.Should().Equal((_Scope, 1));
        _store.Snapshot().Should().NotContain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
    }

    [Fact]
    public async Task should_not_ask_the_guards_when_the_version_cannot_be_retired()
    {
        // given
        using var host = _Host();
        await host.Manager.EnsureAsync(_Scope, AbortToken);

        // when
        var retireActive = () => host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken);
        var missing = await host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 9, AbortToken);

        // then
        await retireActive.Should().ThrowAsync<InvalidOperationException>().WithMessage("*active*");
        missing.Should().BeFalse();
        _first.Counted.Should().BeEmpty();
    }

    [Fact]
    public async Task should_register_a_guard_type_once_however_often_its_setup_runs()
    {
        // given
        using var host = _Host(services =>
            services.AddLookupKeyRetirementGuard<CountingGuard>().AddLookupKeyRetirementGuard<CountingGuard>()
        );
        await _RotateLookupAsync(host);
        CountingGuard.Instances = 0;

        // when
        await host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken);

        // then
        CountingGuard.Instances.Should().Be(1);
    }

    [Fact]
    public async Task should_list_versions_and_say_which_old_lookup_version_can_be_retired()
    {
        // given
        using var host = _Host();
        await _RotateLookupAsync(host);
        _first.Blocking = 4;

        // when
        var run = await _RunKeysAsync(host, "list", "--scope", _Scope);

        // then
        run.ExitCode.Should().Be(0);
        var lines = run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Should().HaveCount(3);
        lines
            .Should()
            .Contain(l =>
                l.StartsWith("Lookup  1  Old", StringComparison.Ordinal)
                && l.EndsWith("Used by 4 stored index(es).", StringComparison.Ordinal)
            );
        lines.Should().Contain(l => l.StartsWith("Lookup  2  Active", StringComparison.Ordinal));
        lines.Should().Contain(l => l.StartsWith("Data    1  Active", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_rotate_the_host_scope_key_from_the_keys_verb()
    {
        // given
        using var host = _Host();
        await host.Manager.EnsureAsync(FieldContext.HostScope, AbortToken);

        // when
        var run = await _RunKeysAsync(host, "rotate", "--host", "--kind", "lookup");

        // then
        run.ExitCode.Should().Be(0);
        run.Output.Should().Be("Lookup key of scope host rotated: version 2 is active.\n");
        _store
            .Snapshot()
            .Should()
            .Contain(k => k.Scope == FieldContext.HostScope && k.Kind == DataKeyKind.Lookup && k.Version == 2);
    }

    [Fact]
    public async Task should_exit_1_and_keep_the_version_when_the_keys_verb_retires_a_version_in_use()
    {
        // given
        using var host = _Host();
        await _RotateLookupAsync(host);
        _first.Blocking = 1;

        // when
        var run = await _RunKeysAsync(host, "retire", "--scope", _Scope, "--version", "1");

        // then
        run.ExitCode.Should().Be(1);
        run.Output.Should().BeEmpty();
        run.Error.Should().Contain("still used by 1 stored blind index(es)");
        _store.Snapshot().Should().Contain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
    }

    [Fact]
    public async Task should_retire_an_unused_version_from_the_keys_verb()
    {
        // given
        using var host = _Host();
        await _RotateLookupAsync(host);

        // when
        var run = await _RunKeysAsync(host, "retire", "--scope", _Scope, "--version", "1");

        // then
        run.ExitCode.Should().Be(0);
        run.Output.Should().Be("Lookup key version 1 of scope 'charity-a' retired.\n");
        _first.Retired.Should().Equal((_Scope, 1));
    }

    [Theory]
    [InlineData(new string[0], "A subcommand is required.")]
    [InlineData(new[] { "shred", "--host" }, "Unknown keys command 'shred'.")]
    [InlineData(new[] { "list" }, "Pass exactly one of --host or --scope <scope>.")]
    [InlineData(new[] { "list", "--host", "--scope", "charity-a" }, "Pass exactly one of --host or --scope <scope>.")]
    [InlineData(new[] { "rotate", "--host" }, "keys rotate needs --kind lookup or --kind data.")]
    [InlineData(
        new[] { "rotate", "--host", "--kind", "signing" },
        "The keys option '--kind' needs lookup or data, not 'signing'."
    )]
    [InlineData(new[] { "retire", "--host" }, "keys retire needs --version <version>.")]
    [InlineData(new[] { "retire", "--host", "--version", "0" }, "needs a whole number above zero, not '0'")]
    [InlineData(new[] { "retire", "--host", "--version" }, "The keys option '--version' needs a value.")]
    [InlineData(new[] { "list", "--force" }, "Unknown keys list option '--force'.")]
    [InlineData(
        new[] { "retire", "--host", "--version", "2", "--kind", "data" },
        "Unknown keys retire option '--kind'."
    )]
    [InlineData(new[] { "list", "--host", "--host" }, "The keys option '--host' is given more than once.")]
    [InlineData(new[] { "list", "--scope", "a", "--scope", "b" }, "The keys option '--scope' is given more than once.")]
    [InlineData(new[] { "list", "--scope", "--host" }, "The keys option '--scope' needs a value.")]
    [InlineData(new[] { "retire", "--scope", "-h" }, "The keys option '--scope' needs a value.")]
    [InlineData(new[] { "list", "--scope", " " }, "use --host for the host scope")]
    [InlineData(new[] { "list", "--scope", "charity-a " }, "The keys option '--scope' is invalid")]
    public async Task should_exit_2_with_the_usage_for_invalid_keys_arguments(string[] args, string error)
    {
        // given
        using var host = _Host();

        // when
        var run = await _RunKeysAsync(host, args);

        // then
        run.ExitCode.Should().Be(2);
        run.Output.Should().BeEmpty();
        run.Error.Should().Contain(error).And.Contain("Usage: keys");
    }

    [Fact]
    public async Task should_exit_1_when_the_keys_verb_retires_a_version_the_scope_does_not_have()
    {
        // given
        using var host = _Host();
        await host.Manager.EnsureAsync(_Scope, AbortToken);

        // when
        var run = await _RunKeysAsync(host, "retire", "--scope", _Scope, "--version", "7");

        // then
        run.ExitCode.Should().Be(1);
        run.Error.Should().StartWith("Lookup key version 7 of scope 'charity-a' was not retired");
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("retire --host --help")]
    public async Task should_print_the_usage_and_exit_0_when_asked_for_help(string commandLine)
    {
        // given
        using var host = _Host();

        // when
        var run = await _RunKeysAsync(host, commandLine.Split(' '));

        // then
        run.ExitCode.Should().Be(0);
        run.Output.Should().StartWith("Usage: keys list");
        run.Error.Should().BeEmpty();
    }

    [Fact]
    public async Task should_say_so_on_stderr_and_exit_0_when_listing_a_scope_with_no_keys()
    {
        // given
        using var host = _Host();

        // when
        var run = await _RunKeysAsync(host, "list", "--scope", "charity-new");

        // then
        run.ExitCode.Should().Be(0);
        run.Output.Should().BeEmpty();
        run.Error.Should().Be("Scope 'charity-new' has no keys.\n");
    }

    [Fact]
    public async Task should_let_every_guard_clean_up_when_the_caller_cancels_after_the_delete()
    {
        // given
        using var host = _Host();
        await _RotateLookupAsync(host);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _first.OnRetired = cancellation.Cancel;

        // when
        var retired = await host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, cancellation.Token);

        // then
        retired.Should().BeTrue();
        _first.Retired.Should().Equal((_Scope, 1));
        _second.Retired.Should().Equal((_Scope, 1));
        _second.RetiredToken.CanBeCanceled.Should().BeFalse();
    }

    [Fact]
    public async Task should_fail_and_keep_the_version_when_a_guard_returns_a_negative_count()
    {
        // given
        using var host = _Host();
        await _RotateLookupAsync(host);
        _first.Blocking = -5;
        _second.Blocking = 3;

        // when
        var retire = () => host.Manager.RetireAsync(_Scope, DataKeyKind.Lookup, 1, AbortToken);

        // then
        await retire.Should().ThrowAsync<InvalidOperationException>().WithMessage("*counted -5 blocking rows*");
        _store.Snapshot().Should().Contain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
    }

    [Fact]
    public async Task should_refuse_to_retire_without_a_guard_in_production_and_keep_the_version()
    {
        // given
        using var host = _Host(services => _UseEnvironment(services, "Production"), withGuards: false);
        await _RotateLookupAsync(host);

        // when
        var run = await _RunKeysAsync(host, "retire", "--scope", _Scope, "--version", "1");

        // then
        run.ExitCode.Should().Be(2);
        run.Output.Should().BeEmpty();
        run.Error.Should().Contain("Refusing to run 'keys retire'").And.Contain("pass --force");
        _store.Snapshot().Should().Contain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
    }

    [Fact]
    public async Task should_retire_without_a_guard_in_production_when_the_operator_passes_force()
    {
        // given
        using var host = _Host(services => _UseEnvironment(services, "Production"), withGuards: false);
        await _RotateLookupAsync(host);

        // when
        var run = await _RunKeysAsync(host, "retire", "--scope", _Scope, "--version", "1", "--force");

        // then
        run.ExitCode.Should().Be(0);
        _store.Snapshot().Should().NotContain(k => k.Kind == DataKeyKind.Lookup && k.Version == 1);
    }

    [Fact]
    public async Task should_retire_with_a_guard_in_production_without_force()
    {
        // given
        using var host = _Host(services => _UseEnvironment(services, "Production"));
        await _RotateLookupAsync(host);

        // when
        var run = await _RunKeysAsync(host, "retire", "--scope", _Scope, "--version", "1");

        // then
        run.ExitCode.Should().Be(0);
        _first.Retired.Should().Equal((_Scope, 1));
    }

    [Fact]
    public async Task should_exit_1_and_name_each_failure_when_a_guard_cleanup_fails_from_the_keys_verb()
    {
        // given
        using var host = _Host();
        await _RotateLookupAsync(host);
        _first.CleanupFailure = new InvalidOperationException("index table locked");

        // when
        var run = await _RunKeysAsync(host, "retire", "--scope", _Scope, "--version", "1");

        // then
        run.ExitCode.Should().Be(1);
        run.Error.Should()
            .StartWith("keys failed: Lookup key version 1 of scope 'charity-a' was retired")
            .And.Contain("index table locked");
    }

    [Fact]
    public async Task should_fail_the_listing_when_a_guard_returns_a_negative_count()
    {
        // given
        using var host = _Host();
        await _RotateLookupAsync(host);
        _first.Blocking = -5;
        _second.Blocking = 3;

        // when
        var run = await _RunKeysAsync(host, "list", "--scope", _Scope);

        // then
        run.ExitCode.Should().Be(1);
        run.Output.Should().BeEmpty();
        run.Error.Should().Contain("counted -5 blocking rows");
    }

    private EncryptionTestHost _Host(Action<IServiceCollection>? configure = null, bool withGuards = true) =>
        new(
            _store,
            configureServices: services =>
            {
                if (withGuards)
                {
                    services.AddScoped<ILookupKeyRetirementGuard>(_ => _first);
                    services.AddScoped<ILookupKeyRetirementGuard>(_ => _second);
                }

                configure?.Invoke(services);
            },
            clock: _clock
        );

    private static void _UseEnvironment(IServiceCollection services, string name)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(name);
        services.AddSingleton(environment);
    }

    private async Task _RotateLookupAsync(EncryptionTestHost host, bool advancePastCacheWindow = true)
    {
        await host.Manager.EnsureAsync(_Scope, AbortToken);
        await host.Manager.RotateAsync(_Scope, DataKeyKind.Lookup, AbortToken);

        if (advancePastCacheWindow)
        {
            _clock.Advance(_CacheDuration);
        }
    }

    private static async Task<KeysRun> _RunKeysAsync(EncryptionTestHost host, params string[] args)
    {
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var exitCode = await host.Services.RunHostCommandAsync<EncryptionKeysCommand>(args, output, error, AbortToken);

        return new KeysRun(exitCode, output.ToString(), error.ToString());
    }

    private sealed record KeysRun(int ExitCode, string Output, string Error);

    private sealed class RecordingGuard : ILookupKeyRetirementGuard
    {
        public int Blocking { get; set; }

        public Exception? CleanupFailure { get; set; }

        public List<(string Scope, int Version)> Counted { get; } = [];

        public List<(string Scope, int Version)> Retired { get; } = [];

        public Action? OnCounted { get; set; }

        public Action? OnRetired { get; set; }

        public CancellationToken RetiredToken { get; private set; }

        public Task<int> CountBlockingAsync(string scope, int version, CancellationToken cancellationToken)
        {
            Counted.Add((scope, version));
            OnCounted?.Invoke();

            return Task.FromResult(Blocking);
        }

        public Task RetiredAsync(string scope, int version, CancellationToken cancellationToken)
        {
            Retired.Add((scope, version));
            RetiredToken = cancellationToken;
            OnRetired?.Invoke();

            return CleanupFailure is null ? Task.CompletedTask : Task.FromException(CleanupFailure);
        }
    }

    private sealed class SettableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class CountingGuard : ILookupKeyRetirementGuard
    {
        public static int Instances;

        public Task<int> CountBlockingAsync(string scope, int version, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Instances);

            return Task.FromResult(0);
        }

        public Task RetiredAsync(string scope, int version, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
