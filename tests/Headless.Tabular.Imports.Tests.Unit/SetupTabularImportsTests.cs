// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class SetupTabularImportsTests : TestBase
{
    [Fact]
    public async Task should_bind_and_check_the_section_the_application_chose()
    {
        // given
        await using var valid = _BuildProvider("ChunkSize");
        await using var misspelled = _BuildProvider("ChunkSiz");

        // when
        var accept = () => valid.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);
        var refuse = () => misspelled.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        await accept.Should().NotThrowAsync();
        valid.GetRequiredService<IOptions<TabularImportsOptions>>().Value.ChunkSize.Should().Be(25);
        (await refuse.Should().ThrowAsync<OptionsValidationException>()).WithMessage(
            "Headless:Tabular:Imports has no option \"ChunkSiz\"*Did you mean \"ChunkSize\"?"
        );
    }

    private static ServiceProvider _BuildProvider(string key)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([KeyValuePair.Create($"Headless:Tabular:Imports:{key}", (string?)"25")])
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessTabularImports(imports =>
        {
            imports.UseInMemory();
            imports.Configure(configuration.GetSection("Headless:Tabular:Imports"));
        });

        return services.BuildServiceProvider();
    }
}
