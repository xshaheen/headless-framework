// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class SetupTabularTests : TestBase
{
    [Fact]
    public async Task should_stop_the_start_when_a_key_of_the_passed_section_is_misspelled()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([KeyValuePair.Create("Tabular:MaxRow", (string?)"25")])
            .Build();
        var services = new ServiceCollection();
        services.AddHeadlessTabular(configuration.GetSection("Tabular"));
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>()).WithMessage("Tabular has no option \"MaxRow\"*");
    }
}
