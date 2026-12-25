// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Oracle;

namespace Tests;

public sealed class ReacquireVerdictTests : TestBase
{
    private const string _Resource = "r";
    private readonly FencingLedger _ledger = new(TimeProvider.System);

    [Fact]
    public void should_pass_when_the_lock_came_back_with_a_higher_token()
    {
        _ledger.Granted("w0", _Resource, 7, 0);
        _Crash();
        _ledger.Released("w0", _Resource, 7);
        _ledger.Granted("w1", _Resource, 8, 0);

        var verdict = _Evaluate();

        verdict.Violations.Should().BeEmpty();
        verdict.HeldAtKill.Should().Be(1);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(3)]
    public void should_flag_a_token_that_did_not_rise_across_the_crash(long token)
    {
        // Nothing was written under token 7, so the issuer rule alone would accept its reuse.
        _ledger.Granted("w0", _Resource, 7, 0);
        _Crash();
        _ledger.Granted("w1", _Resource, token, 0);

        _Evaluate().Violations.Should().ContainSingle().Which.Should().Contain("not above 7");
    }

    [Fact]
    public void should_flag_a_lock_that_never_came_back()
    {
        _ledger.Granted("w0", _Resource, 7, 0);
        _Crash();

        _Evaluate().Violations.Should().ContainSingle().Which.Should().Contain("not granted again after kill 1");
    }

    [Fact]
    public void should_flag_a_run_that_ended_before_the_server_came_back()
    {
        _ledger.Granted("w0", _Resource, 7, 0);
        _ledger.ServerKilled();

        _Evaluate().Violations.Should().ContainSingle().Which.Should().Contain("0 of 1 planned kill(s)");
    }

    [Fact]
    public void should_flag_a_crash_that_met_no_holder()
    {
        _ledger.Granted("w0", _Resource, 7, 0);
        _ledger.Released("w0", _Resource, 7);
        _Crash();
        _ledger.Granted("w1", _Resource, 8, 0);

        _Evaluate().Violations.Should().ContainSingle().Which.Should().Contain("no lock was held at any kill");
    }

    private void _Crash()
    {
        _ledger.ServerKilled();
        _ledger.ServerRestarted();
    }

    private ReacquireVerdict _Evaluate() =>
        ReacquireVerdict.Evaluate(_ledger.Snapshot(), [_Resource], expectedKills: 1);
}
