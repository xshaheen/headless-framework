// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Testing.Tests;

namespace Tests;

public sealed class PostgreSqlJobsDependencyTests : TestBase
{
    [Fact]
    public async Task postgresql_only_host_does_not_pull_in_sql_server_dependencies()
    {
        // The standalone host references the EF store and PostgreSQL provider without the test harness's dependencies.
        var manifest = Path.Combine(
            AppContext.BaseDirectory,
            "fixtures",
            "Headless.Jobs.CancellationProcessFixture.deps.json"
        );
        await using var stream = File.OpenRead(manifest);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: AbortToken);
        var libraries = document
            .RootElement.GetProperty("libraries")
            .EnumerateObject()
            .Select(static library => library.Name.Split('/')[0])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        libraries.Should().Contain("Headless.Jobs.EntityFramework.PostgreSql");
        libraries.Should().Contain("Npgsql");
        libraries.Should().NotContain("Headless.Sql.SqlServer");
        libraries.Should().NotContain("Microsoft.Data.SqlClient");
        libraries.Should().NotContain("System.Security.Cryptography.Pkcs");
        libraries.Should().NotContain("Headless.Sql.Sqlite");
        libraries.Should().NotContain("Microsoft.Data.Sqlite.Core");
    }
}
