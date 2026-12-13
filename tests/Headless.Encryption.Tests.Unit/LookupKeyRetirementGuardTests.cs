// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Encryption;
using Headless.Hosting;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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
            }
        );

    private static void _UseEnvironment(IServiceCollection services, string name)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(name);
        services.AddSingleton(environment);
    }

    private static async Task _RotateLookupAsync(EncryptionTestHost host)
    {
        await host.Manager.EnsureAsync(_Scope, AbortToken);
        await host.Manager.RotateAsync(_Scope, DataKeyKind.Lookup, AbortToken);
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

        public Action? OnRetired { get; set; }

        public CancellationToken RetiredToken { get; private set; }

        public Task<int> CountBlockingAsync(string scope, int version, CancellationToken cancellationToken)
        {
            Counted.Add((scope, version));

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
