// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.Dashboard;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Dashboard;

/// <summary>
/// The module's payload policy under host authentication: a user who may view but not read payloads is refused a run's
/// stored request, and no other route, command answer, or stream change carries it.
/// </summary>
public sealed class JobsPayloadPolicyTests : TestBase
{
    private const string _Secret = "QZX-NATIONAL-ID";
    private const string _CorrelationId = "corr-7";

    // Holds a role no test user signs in with, so every user is refused the payloads.
    private const string _NobodyPolicy = "PrivacyOfficers";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingOperatorLog _log = new();
    private readonly RecordingEventPublisher _published = new();

    [Fact]
    public async Task should_refuse_a_payload_read_from_a_user_without_the_payload_policy()
    {
        // given: payloads need the operators' policy, so the viewer may view but not read them
        await using var app = await _StartAsync(payloadPolicy: "JobsOperators");
        var job = await _StoreRunAsync(app);
        using var client = JobsDashboardHttpHost.Client(app);
        var viewer = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);
        var ops = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.GetAsync(client, _PayloadPath(job.Id), viewer, AbortToken);
        using var served = await JobsDashboardHttpHost.GetAsync(client, _PayloadPath(job.Id), ops, AbortToken);

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync(AbortToken)).Should().NotContain(_Secret);
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        (await served.Content.ReadAsStringAsync(AbortToken)).Should().Contain(_Secret);

        // then: the session tells each user's front end which of the two it gets
        (await _CanReadPayloadAsync(client, viewer)).Should().BeFalse();
        (await _CanReadPayloadAsync(client, ops)).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task should_serve_payloads_to_every_viewer_when_no_payload_policy_is_set(string? policy)
    {
        // given: no payload policy, so the view policy decides
        await using var app = await _StartAsync(policy);
        var job = await _StoreRunAsync(app);
        using var client = JobsDashboardHttpHost.Client(app);
        var viewer = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);

        // when
        using var served = await JobsDashboardHttpHost.GetAsync(client, _PayloadPath(job.Id), viewer, AbortToken);

        // then
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        (await served.Content.ReadAsStringAsync(AbortToken)).Should().Contain(_Secret);
        (await _CanReadPayloadAsync(client, viewer)).Should().BeTrue();
    }

    [Fact]
    public async Task should_carry_the_stored_request_on_no_read_route()
    {
        // given
        await using var app = await _StartAsync(payloadPolicy: "JobsOperators");
        var job = await _StoreRunAsync(app);
        var cronJob = JobsModuleNode.CronJob();
        cronJob.Request = _Request();
        await _Store(app).InsertCronJobsAsync([cronJob], AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var viewer = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);
        const string api = JobsDashboardHttpHost.Api;

        // when
        var bodies = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (
            var path in new[]
            {
                $"{api}/runs",
                $"{api}/runs/{job.Id}",
                $"{api}/runs/{job.Id}/attempts",
                $"{api}/cron-jobs",
                $"{api}/cron-jobs/{cronJob.Id}",
                $"{api}/functions",
                $"{api}/nodes",
                $"{JobsDashboardHttpHost.Commands}/allowed?kind=run&id={job.Id}",
                $"/headless/api/related?module=jobs&kind=run&id={job.Id}",
                "/headless/api/needs-you",
                "/headless/api/overview",
                "/headless/api/counts?product=jobs",
            }
        )
        {
            using var response = await JobsDashboardHttpHost.GetAsync(client, path, viewer, AbortToken);
            bodies[path] = await _OkBodyAsync(response, path);
        }

        foreach (
            var (path, body) in new (string, object)[]
            {
                ($"{api}/runs/search", new { correlationId = _CorrelationId }),
                ("/headless/api/resolve", new { query = job.Id.ToString() }),
                ("/headless/api/trace", new { correlationId = _CorrelationId }),
            }
        )
        {
            using var response = await JobsDashboardHttpHost.PostAsync(client, path, body, viewer, AbortToken);
            bodies[path] = await _OkBodyAsync(response, path);
        }

        // then: the routes that name the run did find it, so an empty answer does not pass as a withheld one
        foreach (var path in new[] { $"{api}/runs", $"{api}/runs/search", "/headless/api/trace" })
        {
            bodies[path].Should().Contain(job.Id.ToString(), "{0} serves the run", path);
        }

        // then: a search for the stored text finds nothing, so a viewer cannot probe the arguments by guessing them
        using var probe = await JobsDashboardHttpHost.GetAsync(
            client,
            $"{api}/runs?search={Uri.EscapeDataString(_Secret)}",
            viewer,
            AbortToken
        );
        probe.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JobsDashboardHttpHost.ReadAsync(probe, AbortToken)).GetProperty("items").GetArrayLength().Should().Be(0);

        bodies[$"{api}/cron-jobs"].Should().Contain(cronJob.Id.ToString());
        bodies
            .Should()
            .AllSatisfy(answer => answer.Value.Should().NotContain(_Secret, "{0} is no payload", answer.Key));
    }

    [Fact]
    public async Task should_carry_the_stored_request_on_no_command_answer_operator_log_entry_or_stream_change()
    {
        // given: nobody passes the payload policy, so the operator may operate but not read payloads
        await using var app = await _StartAsync(_NobodyPolicy);
        var job = await _StoreRunAsync(app);
        using var client = JobsDashboardHttpHost.Client(app);
        var ops = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when: a duplicate copies the stored request to a new run
        using var response = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.duplicate",
            new
            {
                ids = new[] { job.Id.ToString() },
                reason = "retry with the fixed gateway",
                confirmed = true,
            },
            ops,
            AbortToken
        );

        // then: the copy holds the request, and its answer, log entry, and stream change do not
        var body = await _OkBodyAsync(response, "duplicate");
        using var answer = JsonDocument.Parse(body);
        var copyId = answer.RootElement.GetProperty("rows")[0].GetProperty("created").GetProperty("id").GetGuid();
        (await _Store(app).GetTimeJobByIdAsync(copyId, AbortToken))!.Request.Should().Equal(_Request());
        var change = await _published.WaitForAsync(copyId, AbortToken);
        body.Should().NotContain(_Secret);
        change.Projection!.Value.GetRawText().Should().Contain(copyId.ToString()).And.NotContain(_Secret);
        JsonSerializer.Serialize(_log.Entries.Should().ContainSingle().Subject).Should().NotContain(_Secret);
        using var refused = await JobsDashboardHttpHost.GetAsync(client, _PayloadPath(copyId), ops, AbortToken);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("PrivacyOfficers", true)]
    [InlineData("  ", false)]
    public void should_accept_an_empty_or_named_payload_policy_and_refuse_white_space(string? policy, bool valid)
    {
        // when
        var result = new JobsDashboardOptionsValidator().Validate(new JobsDashboardOptions { PayloadPolicy = policy });

        // then: white space names no host policy, so it fails at startup rather than on every request
        result
            .Errors.Exists(static e =>
                string.Equals(e.PropertyName, nameof(JobsDashboardOptions.PayloadPolicy), StringComparison.Ordinal)
            )
            .Should()
            .Be(!valid);
    }

    private Task<WebApplication> _StartAsync(string? payloadPolicy) =>
        JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken, configure: services =>
        {
            services.AddAuthorizationBuilder().AddPolicy(_NobodyPolicy, policy => policy.RequireRole("privacy"));
            services.Configure<JobsDashboardOptions>(options => options.PayloadPolicy = payloadPolicy);
            services.AddSingleton<IDashboardEventPublisher>(_published);
        });

    private async Task<TimeJobEntity> _StoreRunAsync(WebApplication app)
    {
        var job = JobsModuleNode.FailedJob(_time.GetUtcNow());
        job.Request = _Request();
        job.CorrelationId = _CorrelationId;
        await _Store(app).AddTimeJobsAsync([job], AbortToken);

        return job;
    }

    private static byte[] _Request() => Encoding.UTF8.GetBytes($$"""{"nationalId":"{{_Secret}}"}""");

    private static IJobPersistenceProvider<TimeJobEntity, CronJobEntity> _Store(WebApplication app) =>
        app.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

    private static string _PayloadPath(Guid runId) => $"/headless/api/payload?module=jobs&kind=run&id={runId}";

    private static async Task<string> _OkBodyAsync(HttpResponseMessage response, string path)
    {
        var body = await response.Content.ReadAsStringAsync(AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "{0} answered {1}", path, body);

        return body;
    }

    private static async Task<bool> _CanReadPayloadAsync(HttpClient client, string cookie)
    {
        using var response = await JobsDashboardHttpHost.GetAsync(
            client,
            "/headless/api/auth/info",
            cookie,
            AbortToken
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var info = await JobsDashboardHttpHost.ReadAsync(response, AbortToken);

        return info.GetProperty("modules")
            .GetProperty(JobsDashboardOptions.ModuleId)
            .GetProperty("canReadPayload")
            .GetBoolean();
    }
}
