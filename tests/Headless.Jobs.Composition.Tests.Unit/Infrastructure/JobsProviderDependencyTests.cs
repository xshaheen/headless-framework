// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Testing.Tests;

namespace Tests.Infrastructure;

public sealed class JobsProviderDependencyTests : TestBase
{
    [Theory]
    [InlineData("Base", false, false, false)]
    [InlineData("PostgreSql", true, false, false)]
    [InlineData("SqlServer", false, true, false)]
    [InlineData("Sqlite", false, false, true)]
    public async Task each_store_restores_only_its_own_driver(string store, bool postgres, bool sqlServer, bool sqlite)
    {
        // This test host uses all three drivers. Each package's lock file isolates its own restore graph.
        var path = Path.Combine(AppContext.BaseDirectory, "JobsDependencies", store + ".json");
        await using var stream = File.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: AbortToken);
        var targets = document.RootElement.GetProperty("dependencies").EnumerateObject().ToArray();
        targets.Should().NotBeEmpty();

        foreach (var target in targets)
        {
            var packages = target
                .Value.EnumerateObject()
                .Select(x => x.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            packages.Contains("Npgsql").Should().Be(postgres);
            packages.Contains("Microsoft.Data.SqlClient").Should().Be(sqlServer);
            packages.Contains("Microsoft.Data.Sqlite.Core").Should().Be(sqlite);
            if (!sqlServer)
            {
                packages.Should().NotContain("System.Security.Cryptography.Pkcs");
            }
        }
    }
}
