// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Testing.Tests;

namespace Tests;

public sealed class PostgreSqlJobsDependencyTests : TestBase
{
    [Theory]
    [InlineData("Headless.Jobs.Sql")]
    [InlineData("Headless.Jobs.PostgreSql")]
    public async Task the_raw_sql_job_store_packages_depend_on_no_ef_core(string package)
    {
        var closure = await _ReadDependencyClosureAsync(package);

        closure.Should().Contain("Headless.Sql", "the walk must have followed the package's references");
        closure.Should().NotContain(name => name.Contains("EntityFramework", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task postgresql_job_store_does_not_pull_in_other_database_dependencies()
    {
        var closure = await _ReadDependencyClosureAsync("Headless.Jobs.PostgreSql");

        closure.Should().Contain("Npgsql");
        closure.Should().NotContain("Headless.Sql.SqlServer");
        closure.Should().NotContain("Microsoft.Data.SqlClient");
        closure.Should().NotContain("Headless.Sql.Sqlite");
        closure.Should().NotContain("Microsoft.Data.Sqlite.Core");
    }

    // The test host references EF Core for the application-context suites, so its whole manifest cannot answer this;
    // only the libraries reachable from the package can.
    private async Task<HashSet<string>> _ReadDependencyClosureAsync(string package)
    {
        var manifest = Path.Combine(
            AppContext.BaseDirectory,
            $"{typeof(PostgreSqlJobsDependencyTests).Assembly.GetName().Name}.deps.json"
        );
        await using var stream = File.OpenRead(manifest);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: AbortToken);
        var target = document.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
        var dependencies = document
            .RootElement.GetProperty("targets")
            .GetProperty(target)
            .EnumerateObject()
            .ToDictionary(
                static library => library.Name.Split('/')[0],
                static library =>
                    library.Value.TryGetProperty("dependencies", out var direct)
                        ? direct.EnumerateObject().Select(static dependency => dependency.Name).ToArray()
                        : [],
                StringComparer.OrdinalIgnoreCase
            );
        var closure = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(dependencies[package]);

        while (pending.TryPop(out var name))
        {
            if (closure.Add(name) && dependencies.TryGetValue(name, out var next))
            {
                foreach (var dependency in next)
                {
                    pending.Push(dependency);
                }
            }
        }

        return closure;
    }
}
