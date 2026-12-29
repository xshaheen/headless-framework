// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// A service collection that rehearses its blocks as a Test host does. The test projects turn the rehearsal off for
/// the whole process, so this host turns the option back on and registers the environment the factory reads.
/// </summary>
public sealed class RehearsalHost : IAsyncDisposable
{
    /// <summary>The runner's "the repeat failed" entry.</summary>
    public const int RepeatFailedEventId = 15;

    /// <summary>The runner's "ran once, its retry was prevented" entry.</summary>
    public const int NotRehearsedEventId = 16;

    private readonly CapturingLoggerProvider _logs;
    private readonly ServiceProvider _provider;

    private RehearsalHost(CapturingLoggerProvider logs, ServiceProvider provider)
    {
        _logs = logs;
        _provider = provider;
    }

    public IServiceProvider Services => _provider;

    public IUnitOfWorkFactory Factory => _provider.GetRequiredService<IUnitOfWorkFactory>();

    /// <summary>What the unit-of-work packages logged, without EF Core's own entries.</summary>
    public IReadOnlyList<CategoryLogEntry> Logs =>
        [.. _logs.Entries.Where(e => e.Category.StartsWith("Headless.UnitOfWork", StringComparison.Ordinal))];

    public static RehearsalHost Create(
        string environment = EnvironmentNames.Test,
        Action<IServiceCollection>? configure = null
    )
    {
        var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
        services.AddRehearsal(environment);
        services.AddEntityFrameworkUnitOfWork();
        configure?.Invoke(services);

        return new RehearsalHost(
            logs,
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true })
        );
    }

    public ValueTask DisposeAsync()
    {
        return _provider.DisposeAsync();
    }
}

public static class RehearsalServiceCollectionExtensions
{
    /// <summary>Gives the host an environment and turns the rehearsal on, over the test projects' shared default.</summary>
    public static IServiceCollection AddRehearsal(
        this IServiceCollection services,
        string environment = EnvironmentNames.Test
    )
    {
        var hostEnvironment = Substitute.For<IHostEnvironment>();
        hostEnvironment.EnvironmentName.Returns(environment);
        services.AddSingleton(hostEnvironment);
        services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = true);

        return services;
    }
}
