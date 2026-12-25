// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Infrastructure;

/// <summary>A Jobs host refuses a misspelled key in the sections the application passes to the Jobs builder.</summary>
public sealed class JobsUnknownConfigurationKeyTests : TestBase
{
    [Theory]
    [InlineData("Headless:Jobs:Retention", "Suceeded", "Succeeded")]
    [InlineData("Headless:Jobs:Storage", "Shcema", "Schema")]
    public async Task should_stop_startup_when_a_jobs_key_is_misspelled(string section, string key, string expected)
    {
        // given
        await using var provider = _BuildProvider((section + ":" + key, "leftover-value"));

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        var exception = (await act.Should().ThrowAsync<Exception>()).Which;
        exception
            .ToString()
            .Should()
            .Contain($"{section} has no option \"{key}\" (from in-memory configuration). Did you mean \"{expected}\"?")
            .And.NotContain("leftover-value");
    }

    [Fact]
    public async Task should_start_when_every_jobs_key_is_valid()
    {
        // given
        await using var provider = _BuildProvider(
            ("Headless:Jobs:Retention:Succeeded", "1.00:00:00"),
            ("Headless:Jobs:Storage:Schema", "scheduling")
        );

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    private static ServiceProvider _BuildProvider(params (string Key, string Value)[] values)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(value => KeyValuePair.Create(value.Key, (string?)value.Value)))
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessJobs<TimeJobEntity, CronJobEntity>(jobs =>
            jobs.ConfigureRetention(configuration.GetSection("Headless:Jobs:Retention"))
                .ConfigureStorage(configuration.GetSection("Headless:Jobs:Storage"))
        );

        return services.BuildServiceProvider();
    }
}
