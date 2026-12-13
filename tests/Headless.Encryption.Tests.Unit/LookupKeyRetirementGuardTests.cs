// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Encryption;
using Headless.Hosting;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class LookupKeyRetirementGuardTests : TestBase
{
    private const string _Scope = "charity-a";

    private readonly InMemoryDataKeyStore _store = new();
    private readonly RecordingGuard _first = new();
    private readonly RecordingGuard _second = new();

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
    [InlineData(new[] { "rotate", "--host", "--kind", "signing" }, "takes lookup or data, not 'signing'")]
    [InlineData(new[] { "retire", "--host" }, "keys retire needs --version <version>.")]
    [InlineData(new[] { "retire", "--host", "--version", "0" }, "needs a whole number above zero, not '0'")]
    [InlineData(new[] { "retire", "--host", "--version" }, "The keys option '--version' needs a value.")]
    [InlineData(new[] { "list", "--force" }, "Unknown keys option '--force'.")]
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
    public async Task should_exit_2_when_the_keys_verb_retires_a_version_the_scope_does_not_have()
    {
        // given
        using var host = _Host();
        await host.Manager.EnsureAsync(_Scope, AbortToken);

        // when
        var run = await _RunKeysAsync(host, "retire", "--scope", _Scope, "--version", "7");

        // then
        run.ExitCode.Should().Be(2);
        run.Error.Should().Be("Scope 'charity-a' has no lookup key version 7.\n");
    }

    private EncryptionTestHost _Host(Action<IServiceCollection>? configure = null) =>
        new(
            _store,
            configureServices: services =>
            {
                services.AddScoped<ILookupKeyRetirementGuard>(_ => _first);
                services.AddScoped<ILookupKeyRetirementGuard>(_ => _second);
                configure?.Invoke(services);
            }
        );

    private static async Task _RotateLookupAsync(EncryptionTestHost host)
    {
        await host.Manager.EnsureAsync(_Scope, AbortToken);
        await host.Manager.RotateAsync(_Scope, DataKeyKind.Lookup, AbortToken);
    }

    private static async Task<KeysRun> _RunKeysAsync(EncryptionTestHost host, params string[] args)
    {
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        await using var scope = host.Services.CreateAsyncScope();
        var command = scope.ServiceProvider.GetRequiredService<EncryptionKeysCommand>();

        var exitCode = await command.RunAsync(
            new HostCommandContext(args, scope.ServiceProvider, output, error),
            AbortToken
        );

        return new KeysRun(exitCode, output.ToString(), error.ToString());
    }

    private sealed record KeysRun(int ExitCode, string Output, string Error);

    private sealed class RecordingGuard : ILookupKeyRetirementGuard
    {
        public int Blocking { get; set; }

        public Exception? CleanupFailure { get; set; }

        public List<(string Scope, int Version)> Counted { get; } = [];

        public List<(string Scope, int Version)> Retired { get; } = [];

        public Task<int> CountBlockingAsync(string scope, int version, CancellationToken cancellationToken)
        {
            Counted.Add((scope, version));

            return Task.FromResult(Blocking);
        }

        public Task RetiredAsync(string scope, int version, CancellationToken cancellationToken)
        {
            Retired.Add((scope, version));

            return CleanupFailure is null ? Task.CompletedTask : Task.FromException(CleanupFailure);
        }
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
