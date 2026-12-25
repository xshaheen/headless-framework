// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Api;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Tests.UserAgent;

public sealed class UserAgentParserWarmupTests : TestBase
{
    public static TheoryData<string, Action<IServiceCollection>> Registrations =>
        new()
        {
            { "default", static services => services.AddHeadlessUserAgentParser() },
            {
                "configuration",
                static services => services.AddHeadlessUserAgentParser(new ConfigurationBuilder().Build())
            },
            { "options", static services => services.AddHeadlessUserAgentParser(static _ => { }) },
            { "options with services", static services => services.AddHeadlessUserAgentParser(static (_, _) => { }) },
        };

    [Theory]
    [MemberData(nameof(Registrations), DisableDiscoveryEnumeration = true)]
    public void should_register_one_warmup_that_does_not_gate_readiness_when_registered_twice(
        string overload,
        Action<IServiceCollection> register
    )
    {
        var services = new ServiceCollection();
        register(services);
        register(services);
        using var provider = services.BuildServiceProvider();

        var warmup = provider.GetServices<IWarmup>().Should().ContainSingle(overload).Subject;

        warmup.Name.Should().Be("UserAgentParser");
        warmup.GatesReadiness.Should().BeFalse();
    }

    [Fact]
    public async Task should_parse_before_any_request_when_the_host_starts()
    {
        var parsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Services.AddHeadlessUserAgentParser();
        _ReplaceParser(builder.Services, _ =>
        {
            parsed.TrySetResult();
            return null;
        });
        using var host = builder.Build();

        await host.StartAsync(AbortToken);

        await parsed.Task.WaitAsync(AbortToken);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_parse_one_agent_once_when_warmed_up()
    {
        var parsed = new ConcurrentQueue<string>();
        await using var provider = _BuildProvider(agent =>
        {
            parsed.Enqueue(agent);
            return null;
        });

        await _GetWarmup(provider).WarmUpAsync(AbortToken);

        parsed.Should().Equal(UserAgentParserWarmup.Agent);
    }

    [Fact]
    public void should_match_nothing_so_the_warmup_runs_every_kind_of_pattern()
    {
        using var parser = new UserAgentParser(Options.Create(new UserAgentParserOptions()));

        parser.Parse(UserAgentParserWarmup.Agent).Should().BeNull();
    }

    [Fact]
    public async Task should_not_hold_the_calling_thread_when_a_parse_is_slow()
    {
        using var release = new ManualResetEventSlim();
        await using var provider = _BuildProvider(_ =>
        {
            release.Wait(AbortToken);
            return null;
        });

        // The host starts its warm-ups one after another, so a parse on this thread would hold back the others.
        var warmup = _GetWarmup(provider).WarmUpAsync(AbortToken);

        warmup.IsCompleted.Should().BeFalse();
        release.Set();
        await warmup;
    }

    [Fact]
    public async Task should_not_call_the_parser_when_the_application_replaced_it()
    {
        var replacement = Substitute.For<IUserAgentParser>();
        var services = new ServiceCollection();
        services.AddHeadlessUserAgentParser();
        services.Replace(ServiceDescriptor.Singleton(replacement));
        await using var provider = services.BuildServiceProvider();

        await _GetWarmup(provider).WarmUpAsync(AbortToken);

        replacement.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_complete_when_the_application_removed_the_parser()
    {
        var services = new ServiceCollection();
        services.AddHeadlessUserAgentParser();
        services.RemoveAll<IUserAgentParser>();
        await using var provider = services.BuildServiceProvider();

        var act = () => _GetWarmup(provider).WarmUpAsync(AbortToken);

        await act.Should().NotThrowAsync();
    }

    private static IWarmup _GetWarmup(IServiceProvider provider) => provider.GetServices<IWarmup>().Single();

    private static ServiceProvider _BuildProvider(Func<string, UserAgentInfo?> parser)
    {
        var services = new ServiceCollection();
        services.AddHeadlessUserAgentParser();
        _ReplaceParser(services, parser);

        return services.BuildServiceProvider();
    }

    private static void _ReplaceParser(IServiceCollection services, Func<string, UserAgentInfo?> parser)
    {
        services.Replace(
            ServiceDescriptor.Singleton<IUserAgentParser>(provider => new UserAgentParser(
                provider.GetRequiredService<IOptions<UserAgentParserOptions>>(),
                parser
            ))
        );
    }
}
