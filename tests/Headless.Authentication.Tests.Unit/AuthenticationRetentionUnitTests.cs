// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Tests;

public sealed class AuthenticationRetentionUnitTests : TestBase
{
    private const string _Pepper = "unit-test-pepper-at-least-32-characters-long-001";

    [Fact]
    public async Task should_register_only_enabled_retention_targets_for_partial_configurations()
    {
        // Sessions only
        var sessionServices = new ServiceCollection();
        sessionServices.AddLogging();
        sessionServices.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.test";
                j.Audiences = ["api"];
                j.AddSymmetricKey("k1", _Pepper);
            });
            auth.AddSessions(s => s.Pepper = _Pepper);
        });
        await using var sessionProvider = sessionServices.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var sessionTargets = await sessionProvider.GetRequiredService<IRetentionRunner>().ListTargetsAsync(AbortToken);
        sessionTargets.Select(static t => t.Name).Should().Equal("authentication.sessions");

        // Challenges only
        var challengeServices = new ServiceCollection();
        challengeServices.AddLogging();
        challengeServices.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddChallenges(c => c.Pepper = _Pepper);
        });
        await using var challengeProvider = challengeServices.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var challengeTargets = await challengeProvider
            .GetRequiredService<IRetentionRunner>()
            .ListTargetsAsync(AbortToken);
        challengeTargets.Select(static t => t.Name).Should().Equal("authentication.challenges");
    }

    [Fact]
    public async Task should_run_sessions_retention_target_with_scoped_custom_session_store_under_validate_scopes()
    {
        // given: custom Scoped ISessionStore to prove RetentionRunner's AsyncServiceScope avoids captive-dependency errors
        var store = Substitute.For<ISessionStore>();
        store.PurgeExpiredAsync(Arg.Any<TimeSpan>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(3);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.test";
                j.Audiences = ["api"];
                j.AddSymmetricKey("k1", _Pepper);
            });
            auth.AddSessions(s => s.Pepper = _Pepper);
        });
        services.AddScoped<ISessionStore>(_ => store);

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );

        // when
        var summary = await provider.GetRequiredService<IRetentionRunner>().RunAllAsync(AbortToken);

        // then
        summary.HasFailures.Should().BeFalse();
        summary.TotalDeletedCount.Should().Be(3);
    }

    [Fact]
    public void should_reject_retention_windows_above_max_or_invalid_batch_bounds()
    {
        var sessionServices = new ServiceCollection();
        sessionServices.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s =>
            {
                s.Pepper = _Pepper;
                s.RevokedRetention = TimeSpan.FromDays(36_501);
            });
        });
        using var sp1 = sessionServices.BuildServiceProvider();
        var act1 = () => sp1.GetRequiredService<IOptions<SessionOptions>>().Value;
        act1.Should().Throw<OptionsValidationException>();

        var challengeServices = new ServiceCollection();
        challengeServices.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddChallenges(c =>
            {
                c.Pepper = _Pepper;
                c.ConsumedRetention = TimeSpan.FromDays(36_501);
            });
        });
        using var sp2 = challengeServices.BuildServiceProvider();
        var act2 = () => sp2.GetRequiredService<IOptions<ChallengeOptions>>().Value;
        act2.Should().Throw<OptionsValidationException>();

        var badBatchServices = new ServiceCollection();
        badBatchServices.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s =>
            {
                s.Pepper = _Pepper;
                s.Retention.BatchSize = 4_001;
            });
        });
        using var sp3 = badBatchServices.BuildServiceProvider();
        var act3 = () => sp3.GetRequiredService<IOptions<SessionOptions>>().Value;
        act3.Should().Throw<OptionsValidationException>();
    }
}
