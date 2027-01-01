// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests.MultiTenancy;

public sealed class TenantPropagationScheduleMiddlewareTests : TestBase
{
    private const string _Function = "tenancy-fn";
    private static readonly JobFunctionDescriptor _Descriptor = new(_Function, null, "", JobPriority.Normal, 0);

    [Fact]
    public async Task explicit_tenant_wins_over_a_different_ambient_tenant()
    {
        var job = new TimeJobEntity { Function = _Function, TenantId = "explicit" };

        var nextCalled = await _InvokeAsync(job, ambientTenant: "ambient", propagate: true);

        nextCalled.Should().BeTrue();
        job.TenantId.Should().Be("explicit");
    }

    [Fact]
    public async Task ambient_is_captured_when_no_explicit_tenant_and_propagation_enabled()
    {
        var job = new TimeJobEntity { Function = _Function };

        var nextCalled = await _InvokeAsync(job, ambientTenant: "t1", propagate: true);

        nextCalled.Should().BeTrue();
        job.TenantId.Should().Be("t1");
    }

    [Fact]
    public async Task propagation_disabled_does_not_capture_the_ambient_tenant()
    {
        var job = new TimeJobEntity { Function = _Function };

        var nextCalled = await _InvokeAsync(job, ambientTenant: "t1", propagate: false);

        nextCalled.Should().BeTrue();
        job.TenantId.Should().BeNull();
    }

    [Fact]
    public async Task strict_mode_rejects_a_tenantless_non_system_job()
    {
        var job = new TimeJobEntity { Function = _Function };

        var act = () => _InvokeAsync(job, ambientTenant: null, propagate: true, strict: true);

        await act.Should().ThrowAsync<MissingTenantContextException>();
    }

    [Fact]
    public async Task strict_disabled_keeps_a_tenantless_job_without_rejection()
    {
        var job = new TimeJobEntity { Function = _Function };

        var nextCalled = await _InvokeAsync(job, ambientTenant: null, propagate: false, strict: false);

        nextCalled.Should().BeTrue();
        job.TenantId.Should().BeNull();
    }

    [Fact]
    public async Task system_job_persists_a_null_tenant_and_does_not_reject()
    {
        var job = new TimeJobEntity { Function = _Function, IsSystemJob = true };

        var nextCalled = await _InvokeAsync(job, ambientTenant: null, propagate: true, strict: true);

        nextCalled.Should().BeTrue();
        job.TenantId.Should().BeNull();
    }

    [Fact]
    public async Task system_job_with_an_ambient_tenant_is_rejected()
    {
        var job = new TimeJobEntity { Function = _Function, IsSystemJob = true };

        var act = () => _InvokeAsync(job, ambientTenant: "t1", propagate: true);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task system_job_with_an_explicit_tenant_is_rejected()
    {
        var job = new TimeJobEntity
        {
            Function = _Function,
            IsSystemJob = true,
            TenantId = "t1",
        };

        var act = () => _InvokeAsync(job, ambientTenant: null, propagate: true);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task cron_definition_carrying_a_tenant_is_rejected()
    {
        var cron = new CronJobEntity { Function = _Function, TenantId = "t1" };

        var act = () => _InvokeAsync(cron, ambientTenant: null, propagate: true);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task cron_definition_never_captures_the_ambient_tenant()
    {
        var cron = new CronJobEntity { Function = _Function };

        var nextCalled = await _InvokeAsync(cron, ambientTenant: "t1", propagate: true);

        nextCalled.Should().BeTrue();
        cron.TenantId.Should().BeNull();
    }

    [Fact]
    public async Task over_length_explicit_tenant_is_rejected()
    {
        var job = new TimeJobEntity
        {
            Function = _Function,
            TenantId = new string('x', JobsTenancyOptions.TenantIdMaxLength + 1),
        };

        var act = () => _InvokeAsync(job, ambientTenant: null, propagate: false);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task over_length_ambient_tenant_is_rejected()
    {
        var job = new TimeJobEntity { Function = _Function };

        var act = () =>
            _InvokeAsync(
                job,
                ambientTenant: new string('x', JobsTenancyOptions.TenantIdMaxLength + 1),
                propagate: true
            );

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task blank_explicit_tenant_is_rejected(string blank)
    {
        var job = new TimeJobEntity { Function = _Function, TenantId = blank };

        var act = () => _InvokeAsync(job, ambientTenant: null, propagate: false);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task whitespace_ambient_tenant_is_rejected()
    {
        var job = new TimeJobEntity { Function = _Function };

        var act = () => _InvokeAsync(job, ambientTenant: "   ", propagate: true);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Theory]
    [InlineData("leading-space")]
    [InlineData("trailing-space")]
    [InlineData("leading-tab")]
    [InlineData("nul")]
    [InlineData("newline")]
    [InlineData("high-surrogate")]
    [InlineData("low-surrogate")]
    public async Task explicit_tenant_with_non_portable_characters_or_surrounding_whitespace_is_rejected(string kind)
    {
        var badTenant = _BadTenant(kind);
        var job = new TimeJobEntity { Function = _Function, TenantId = badTenant };

        var act = () => _InvokeAsync(job, ambientTenant: null, propagate: false);

        var ex = await act.Should().ThrowAsync<JobValidationException>();
        ex.Which.Message.Should().NotContain(badTenant);
    }

    [Theory]
    [InlineData("leading-space")]
    [InlineData("trailing-space")]
    [InlineData("leading-tab")]
    [InlineData("nul")]
    [InlineData("newline")]
    [InlineData("high-surrogate")]
    [InlineData("low-surrogate")]
    public async Task ambient_tenant_with_non_portable_characters_or_surrounding_whitespace_is_rejected_and_logged_without_value(
        string kind
    )
    {
        var badTenant = _BadTenant(kind);
        var job = new TimeJobEntity { Function = _Function };
        var logger = new CapturingLogger<TenantPropagationScheduleMiddleware>();

        var act = () => _InvokeAsync(job, ambientTenant: badTenant, propagate: true, logger: logger);

        var ex = await act.Should().ThrowAsync<JobValidationException>();
        ex.Which.Message.Should().NotContain(badTenant);
        var entry = logger.Entries.Should().ContainSingle(x => x.EventId == 3401).Subject;
        entry.Message.Should().Contain(badTenant.Length.ToString(CultureInfo.InvariantCulture));
        entry.Message.Should().NotContain(badTenant);
    }

    private static string _BadTenant(string kind) =>
        kind switch
        {
            "leading-space" => " acme",
            "trailing-space" => "acme ",
            "leading-tab" => "\tacme",
            "nul" => "acme\0",
            "newline" => "ac\nme",
            "high-surrogate" => "acme\uD800",
            "low-surrogate" => "acme\uDC00",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    [Theory]
    [InlineData("acme corp")]
    [InlineData("شركة-αβγ")]
    [InlineData(null)]
    public async Task valid_tenant_ids_including_inner_space_non_ascii_and_max_length_are_accepted(string? candidate)
    {
        var tenantId = candidate ?? new string('a', JobsTenancyOptions.TenantIdMaxLength);
        var explicitJob = new TimeJobEntity { Function = _Function, TenantId = tenantId };
        var ambientJob = new TimeJobEntity { Function = _Function };

        await _InvokeAsync(explicitJob, ambientTenant: null, propagate: false);
        await _InvokeAsync(ambientJob, ambientTenant: tenantId, propagate: true);

        explicitJob.TenantId.Should().Be(tenantId);
        ambientJob.TenantId.Should().Be(tenantId);
    }

    [Fact]
    public async Task an_explicit_tenant_differing_from_ambient_is_kept_by_default()
    {
        // Lateral path default: explicit wins even against a different ambient tenant (documented in-process trust
        // model); the mismatch is logged, never rejected, unless the seam opts in.
        var job = new TimeJobEntity { Function = _Function, TenantId = "t2" };

        await _InvokeAsync(job, ambientTenant: "t1", propagate: true);

        job.TenantId.Should().Be("t2");
    }

    [Fact]
    public async Task an_explicit_tenant_differing_from_ambient_is_rejected_when_opted_in()
    {
        var job = new TimeJobEntity { Function = _Function, TenantId = "t2" };

        var act = () => _InvokeAsync(job, ambientTenant: "t1", propagate: true, rejectCrossTenant: true);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task an_explicit_tenant_matching_ambient_passes_with_rejection_enabled()
    {
        var job = new TimeJobEntity { Function = _Function, TenantId = "t1" };

        await _InvokeAsync(job, ambientTenant: "t1", propagate: true, rejectCrossTenant: true);

        job.TenantId.Should().Be("t1");
    }

    [Fact]
    public async Task an_explicit_tenant_from_system_scope_passes_with_rejection_enabled()
    {
        // Cron fan-out shape: system-scope code (no ambient tenant) schedules explicit-tenant jobs — the lateral
        // guard never applies without a present ambient tenant.
        var job = new TimeJobEntity { Function = _Function, TenantId = "t2" };

        await _InvokeAsync(job, ambientTenant: null, propagate: true, rejectCrossTenant: true);

        job.TenantId.Should().Be("t2");
    }

    private async Task<bool> _InvokeAsync(
        BaseJobEntity job,
        string? ambientTenant,
        bool propagate,
        bool strict = false,
        bool rejectCrossTenant = false,
        ILogger<TenantPropagationScheduleMiddleware>? logger = null
    )
    {
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns(ambientTenant);
        var options = Options.Create(
            new JobsTenancyOptions
            {
                PropagateTenant = propagate,
                TenantContextRequired = strict,
                RejectCrossTenantEnqueue = rejectCrossTenant,
            }
        );
        var middleware = new TenantPropagationScheduleMiddleware(tenant, options, logger);
        var context = new JobScheduleContext(_Descriptor, job, NullServiceProvider.Instance);
        var nextCalled = false;

        await middleware.InvokeAsync(
            context,
            _ =>
            {
                nextCalled = true;
                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        return nextCalled;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, int EventId, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Entries.Add((logLevel, eventId.Id, formatter(state, exception)));
        }
    }
}
