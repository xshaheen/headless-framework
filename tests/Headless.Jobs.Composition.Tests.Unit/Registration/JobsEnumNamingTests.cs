// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;
using Headless.Jobs;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Registration;

public sealed class JobsEnumNamingTests : TestBase
{
    private const string _NumberedRequest = """{"State":1,"Storage":2}""";

    [Fact]
    public void should_write_requests_with_numbers_without_a_naming()
    {
        _Write(_Options(named: false)).Should().Be(_NumberedRequest);
    }

    [Fact]
    public void should_write_application_enums_by_the_naming_and_read_a_request_stored_before_it()
    {
        var options = _Options(named: true);

        // A framework enum keeps the number an older node reads.
        _Write(options).Should().Be("""{"State":"in_progress","Storage":2}""");
        _Read(options, """{"State":"in_progress","Storage":2}""").Should().Be(_Request);
        _Read(options, _NumberedRequest).Should().Be(_Request);
    }

    [Fact]
    public void should_keep_the_enum_converter_the_application_chose()
    {
        var options = _Options(named: true, jobs =>
            jobs.ConfigureRequestJsonOptions(json => json.Converters.Add(new JsonStringEnumConverter()))
        );

        _Write(options).Should().Be("""{"State":"InProgress","Storage":"SamePolicy"}""");
    }

    private static readonly NamedRequest _Request = new(RequestState.InProgress, EnumStorageNaming.SamePolicy);

    private static string _Write(JobsRequestSerializationOptions options)
    {
        return JobsHelper.ReadJobRequestAsString(JobsHelper.CreateJobRequest(_Request, options), options);
    }

    private static NamedRequest? _Read(JobsRequestSerializationOptions options, string json)
    {
        var stored = JobsHelper.CreateJobRequest(Encoding.UTF8.GetBytes(json), options);

        return JobsHelper.ReadJobRequest<NamedRequest>(stored, options);
    }

    private static JobsRequestSerializationOptions _Options(
        bool named,
        Action<JobsOptionsBuilder<TimeJobEntity, CronJobEntity>>? configure = null
    )
    {
        var services = new ServiceCollection();
        services.AddHeadlessJobs(configure);

        if (named)
        {
            services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);
        }

        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<JobsRequestSerializationOptions>();
    }

    private sealed record NamedRequest(RequestState State, EnumStorageNaming Storage);

    private enum RequestState
    {
        Queued = 0,
        InProgress = 1,
    }
}
