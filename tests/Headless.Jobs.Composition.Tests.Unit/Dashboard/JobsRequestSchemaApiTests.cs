// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using GeneratedFixture = Headless.Jobs.GeneratedDiscoveryFixture;

namespace Tests.Dashboard;

/// <summary>
/// The request schema and example of generated jobs as the dashboard and the host manifest show them, and the step a
/// refused chain names.
/// </summary>
public sealed class JobsRequestSchemaApiTests : TestBase
{
    private const string _Typed = GeneratedFixture.DiscoveryJobs.FunctionName;
    private const string _Requestless = GeneratedFixture.DiscoveryCloseDay.FunctionName;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingOperatorLog _log = new();

    [Fact]
    public async Task should_serve_the_schema_and_example_of_a_tuned_function_with_a_configured_cron()
    {
        // given
        await using var app = await _StartAsync();

        // when
        var functions = await _FunctionsAsync(app);

        // then
        var typed = functions[_Typed];
        typed.GetProperty("maxConcurrency").GetInt32().Should().Be(7);
        typed.GetProperty("cronExpression").GetString().Should().Be("0 0 3 * * *");
        typed.GetProperty("requestSchema").GetProperty("properties").TryGetProperty("Value", out _).Should().BeTrue();
        typed.GetProperty("requestExample").GetProperty("Value").GetString().Should().Be("string");

        functions[_Requestless].TryGetProperty("requestSchema", out _).Should().BeFalse();
        functions[_Requestless].TryGetProperty("requestExample", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task should_serve_no_schema_to_a_host_whose_serializer_renames_members_and_matches_case(
        bool caseInsensitive,
        bool served
    )
    {
        // given
        await using var app = await _StartAsync(jobs =>
            jobs.ConfigureRequestJsonOptions(options =>
            {
                options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                options.PropertyNameCaseInsensitive = caseInsensitive;
            })
        );

        // when
        var functions = await _FunctionsAsync(app);

        // then
        functions[_Typed].TryGetProperty("requestSchema", out _).Should().Be(served);
        functions[_Typed].TryGetProperty("requestExample", out _).Should().Be(served);
    }

    [Fact]
    public async Task should_print_the_schema_and_example_in_the_host_manifest()
    {
        // given
        await using var app = await _StartAsync();
        var section = app
            .Services.GetServices<IHostManifestSection>()
            .Single(x => string.Equals(x.Name, "jobs", StringComparison.Ordinal));
        using var stream = new MemoryStream();

        // when
        await using (var writer = new Utf8JsonWriter(stream))
        {
            section.Write(writer);
        }

        // then
        using var document = JsonDocument.Parse(stream.ToArray());
        var functions = document
            .RootElement.GetProperty("functions")
            .EnumerateArray()
            .ToDictionary(x => x.GetProperty("name").GetString()!, StringComparer.Ordinal);
        functions[_Typed].GetProperty("requestSchema").GetProperty("type").GetString().Should().Be("object");
        functions[_Typed].GetProperty("requestExample").GetProperty("Value").GetString().Should().Be("string");
        functions[_Requestless].TryGetProperty("requestSchema", out _).Should().BeFalse();
        functions[_Requestless].TryGetProperty("requestExample", out _).Should().BeFalse();
    }

    [Fact]
    public async Task should_name_the_chain_step_whose_request_it_cannot_read()
    {
        // given
        await using var app = await _StartAsync();
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);
        var body = new
        {
            function = _Requestless,
            children = new object[]
            {
                new { function = _Requestless },
                new { function = _Typed, request = "not an object" },
            },
        };

        // when
        using var response = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            body,
            cookie,
            AbortToken
        );

        // then
        (await JobsDashboardHttpHost.RulesAsync(response, AbortToken)).Keys.Should().Equal("children[1].request");
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        (await store.GetTimeJobsAsync(static _ => true, AbortToken)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"Value":{"type":"string"}}}""", true)]
    [InlineData("""{"type":"object","properties":{"InvoiceId":{"type":"string"}}}""", false)]
    [InlineData("""{"type":"array","items":{"type":"object","properties":{"InvoiceId":{}}}}""", false)]
    [InlineData("""{"$ref":"#/$defs/A","$defs":{"A":{"type":"object","properties":{"InvoiceId":{}}}}}""", false)]
    public void should_refuse_a_schema_whose_names_a_snake_case_serializer_would_drop(string schema, bool read)
    {
        // given
        var serialization = new JobsRequestSerializationOptions
        {
            SerializerOptions = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                PropertyNameCaseInsensitive = true,
            },
        };
        using var document = JsonDocument.Parse(schema);

        // when, then
        serialization.ReadsSchemaNames(document.RootElement).Should().Be(read);
    }

    private Task<WebApplication> _StartAsync(Action<JobsOptionsBuilder>? configureJobs = null) =>
        JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken, addJobs: false, configure: services =>
        {
            services.AddSingleton<IConfiguration>(
                new ConfigurationBuilder()
                    .AddInMemoryCollection(
                        new Dictionary<string, string?>(StringComparer.Ordinal)
                        {
                            ["Jobs:Discovery:Cron"] = "0 0 3 * * *",
                        }
                    )
                    .Build()
            );
            services.AddSingleton<GeneratedFixture.DiscoveryScheduleMiddleware>();
            services.AddHeadlessJobs(jobs =>
            {
                jobs.DisableBackgroundServices()
                    .AddModule<GeneratedFixture.DiscoveryModule>()
                    .Tune(_Typed, job => job.Concurrency(7));
                configureJobs?.Invoke(jobs);
            });
        });

    private async Task<Dictionary<string, JsonElement>> _FunctionsAsync(WebApplication app)
    {
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);
        using var response = await JobsDashboardHttpHost.GetAsync(
            client,
            JobsDashboardHttpHost.Api + "/functions",
            cookie,
            AbortToken
        );
        var body = await JobsDashboardHttpHost.ReadAsync(response, AbortToken);

        return body.GetProperty("items")
            .EnumerateArray()
            .ToDictionary(x => x.GetProperty("name").GetString()!, x => x.Clone(), StringComparer.Ordinal);
    }
}
