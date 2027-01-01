// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.RegularExpressions;
using Headless.Primitives;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NCrontab;

namespace Tests;

public sealed partial class JobSectionTests
{
    [Fact]
    public void explicit_contract_metadata_is_stable_across_source_reference_order_and_clr_rename()
    {
        const string usings =
            "using System.Threading; using System.Threading.Tasks; using Headless.Jobs; using Headless.Primitives; ";
        const string first =
            usings
            + "[Job(\"stable.contract\", ContractVersion = \"schema-v2\")] public sealed class OldName : IJob { public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => default; }";
        const string renamed =
            usings
            + "[Job(\"stable.contract\", ContractVersion = \"schema-v2\")] public sealed class NewName : IJob { public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => default; }";
        const string other =
            usings
            + "[Job(\"other.contract\", ContractVersion = \"v3\")] public sealed class Other : IJob { public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => default; }";
        var referenceA = JobGeneratorTestHelper.EmitReference(
            "ContractReferenceA",
            "public sealed class ReferenceA { }",
            out var diagnosticsA
        );
        var referenceB = JobGeneratorTestHelper.EmitReference(
            "ContractReferenceB",
            "public sealed class ReferenceB { }",
            out var diagnosticsB
        );
        diagnosticsA.Concat(diagnosticsB).Should().NotContain(x => x.Severity == DiagnosticSeverity.Error);
        var forward = JobGeneratorTestHelper.Run(
            [("first.cs", first), ("other.cs", other)],
            out var forwardDiagnostics,
            referenceA,
            referenceB
        );
        var reverse = JobGeneratorTestHelper.Run(
            [("other.cs", other), ("first.cs", first)],
            out var reverseDiagnostics,
            referenceB,
            referenceA
        );
        var rename = JobGeneratorTestHelper.Run(
            [("first.cs", renamed), ("other.cs", other)],
            out var renameDiagnostics,
            referenceA,
            referenceB
        );
        forwardDiagnostics
            .Concat(reverseDiagnostics)
            .Concat(renameDiagnostics)
            .Should()
            .NotContain(x => x.Severity == DiagnosticSeverity.Error);

        // From the fact, only the identity: the class it names is where the job lives, which a rename does change.
        static string[] Contracts(GeneratorDriver driver) =>
            [
                .. driver
                    .GetRunResult()
                    .GeneratedTrees.SelectMany(tree => tree.ToString().Split('\n'))
                    .Where(line =>
                        line.Contains("descriptors.Add(", StringComparison.Ordinal)
                        || line.Contains("ModuleFact(\"job\"", StringComparison.Ordinal)
                    )
                    .Select(line => line[Math.Max(line.IndexOf("Identity = ", StringComparison.Ordinal), 0)..]),
            ];
        Contracts(forward).Should().Equal(Contracts(reverse));
        Contracts(forward).Should().Equal(Contracts(rename));
        Contracts(forward).Should().Contain(line => line.Contains("\"schema-v2\"", StringComparison.Ordinal));
    }

    [Fact]
    public void should_use_the_headless_framework_diagnostic_prefix_for_every_descriptor()
    {
        var diagnosticIds = typeof(Headless.Modules.Generator.Jobs.DiagnosticDescriptors)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => field.GetValue(null))
            .OfType<DiagnosticDescriptor>()
            .Select(descriptor => descriptor.Id);

        // A retired number is not used again.
        diagnosticIds
            .Should()
            .BeEquivalentTo(
                Enumerable
                    .Range(1, 27)
                    .Where(number => number is not (2 or 6 or 10 or 18))
                    .Select(number => $"HF{number:000}")
            );
    }

    [Fact]
    public Task should_generate_descriptors_for_jobs_with_and_without_arguments()
    {
        var driver = JobGeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            namespace Demo;

            public sealed record CreateInvoice(string Number);

            [Job(
                "invoice.create",
                Cron = "0 */5 * * * *",
                Priority = JobPriority.High,
                MaxConcurrency = 3,
                ContractVersion = "schema-v2"
            )]
            public sealed class CreateInvoiceJob : IJob<CreateInvoice>
            {
                public ValueTask<Result> ExecuteAsync(JobContext<CreateInvoice> context, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(Result.Success);
            }

            [Job("invoice.cleanup")]
            public sealed class CleanupJob : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """,
            out var compilationDiagnostics
        );

        compilationDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return Verify(driver).UseDirectory("Snapshots");
    }

    [Fact]
    public void should_report_a_job_class_that_implements_no_job_interface_at_the_attribute()
    {
        const string source = """
            [Job("billing.close-day")]
            public sealed class CloseDay
            {
            }
            """;
        var driver = JobGeneratorTestHelper.Run(_Usings + source, out _);

        var diagnostic = driver.GetRunResult().Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HF009");
        diagnostic
            .Location.SourceTree!.ToString()[diagnostic.Location.SourceSpan.Start..diagnostic.Location.SourceSpan.End]
            .Should()
            .Be("Job(\"billing.close-day\")");
        _GeneratedSource(driver).Should().NotContain("functions.Add(", "a job that breaks a rule is not registered");
    }

    [Fact]
    public void should_report_a_job_class_that_implements_more_than_one_job_interface()
    {
        var diagnostics = _Diagnostics(
            """
            public sealed record First;
            public sealed record Second;

            [Job("billing.ambiguous")]
            public sealed class Ambiguous : IJob, IJob<First>, IJob<Second>
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                public ValueTask<Result> ExecuteAsync(JobContext<First> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                public ValueTask<Result> ExecuteAsync(JobContext<Second> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """
        );

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF009");
    }

    [Fact]
    public void should_report_duplicate_job_identities()
    {
        var diagnostics = _Diagnostics(_Job("billing.duplicate", "First") + "\n" + _Job("billing.duplicate", "Second"));

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF005");
    }

    [Fact]
    public void should_report_two_jobs_that_take_the_same_argument_type()
    {
        var driver = JobGeneratorTestHelper.Run(
            _Usings
                + """
                public sealed record InvoiceArgs(int Id);

                [Job("billing.send-invoice")]
                public sealed class SendInvoice : IJob<InvoiceArgs>
                {
                    public ValueTask<Result> ExecuteAsync(JobContext<InvoiceArgs> context, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(Result.Success);
                }

                [Job("billing.resend-invoice")]
                public sealed class ResendInvoice : IJob<InvoiceArgs>
                {
                    public ValueTask<Result> ExecuteAsync(JobContext<InvoiceArgs> context, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(Result.Success);
                }
                """,
            out _
        );

        var diagnostic = driver.GetRunResult().Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HF011");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("InvoiceArgs");
        _GeneratedSource(driver).Should().NotContain("functions.Add(", "a job that breaks a rule is not registered");
    }

    [Fact]
    public void should_allow_several_jobs_without_arguments()
    {
        var diagnostics = _Diagnostics(_Job("billing.first", "First") + "\n" + _Job("billing.second", "Second"));

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("closeDay")]
    [InlineData("")]
    [InlineData(" billing.close-day")]
    [InlineData("billing.close-day ")]
    [InlineData(".close-day")]
    [InlineData("billing.")]
    [InlineData("billing..close-day")]
    [InlineData("billing.close\u0001day")]
    public void should_report_an_identity_that_is_not_in_owner_name_form(string identity)
    {
        var diagnostics = _Diagnostics(_Job(identity, "CloseDay"));

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF004");
    }

    [Fact]
    public void should_report_an_identity_longer_than_the_storage_limit()
    {
        var diagnostics = _Diagnostics(_Job("billing." + new string('x', 193), "CloseDay"));

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF004");
    }

    [Theory]
    [InlineData("billing.close-day")]
    [InlineData("billing.reports.close-day")]
    [InlineData("b.c")]
    public void should_accept_an_identity_in_owner_name_form(string identity)
    {
        _Diagnostics(_Job(identity, "CloseDay")).Should().BeEmpty();
    }

    [Fact]
    public void should_accept_an_identity_at_the_storage_limit()
    {
        _Diagnostics(_Job("billing." + new string('x', 192), "CloseDay")).Should().BeEmpty();
    }

    [Fact]
    public void should_report_a_null_identity()
    {
        var diagnostics = _Diagnostics(
            """
            [Job(null!)]
            public sealed class CloseDay : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """
        );

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF004");
    }

    [Fact]
    public void should_report_an_invalid_literal_cron_expression()
    {
        var diagnostics = _Diagnostics(_Job("billing.close-day", "CloseDay", ", Cron = \"not a cron\""));

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF003");
    }

    [Theory]
    [InlineData("0 0 9 * * MON-FRI")]
    [InlineData("0 0 0 1 JAN,JUL *")]
    [InlineData("0 0 9 * * mon")]
    [InlineData("0 0 9 * * Monday")]
    [InlineData("0 0 9 * * M")]
    [InlineData("0 0 9 * * THURS")]
    [InlineData("0 0 9 * * SUN-SAT")]
    [InlineData("0 0 9 * * MON,WED,FRI")]
    [InlineData("0 0 9 * * MON-FRI/2")]
    [InlineData("0 0 9 * * 1-FRI")]
    [InlineData("0 0 0 1 jan-Mar *")]
    [InlineData("0 0 0 1 SEPT *")]
    [InlineData("0 0 0 1 JAN/2 *")]
    public void should_accept_the_cron_names_the_scheduler_accepts(string cron)
    {
        _RuntimeAccepts(cron).Should().BeTrue("the scheduler is the reference for which names are valid");

        _Diagnostics(_Job("billing.close-day", "CloseDay", $", Cron = \"{cron}\"")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("0 0 9 * * FUNDAY")]
    [InlineData("0 0 9 * * MONX")]
    [InlineData("0 0 9 * * MONDAYX")]
    [InlineData("0 0 9 * * MÖN")]
    [InlineData("0 0 9 * * MON1")]
    [InlineData("0 0 9 * * MON*")]
    [InlineData("0 0 9 * * MON,")]
    [InlineData("0 0 9 * * 5*")]
    [InlineData("0 0 9 * * 1,")]
    [InlineData("0 0 9 * * */MON")]
    [InlineData("0 0 9 * * JAN")]
    [InlineData("0 0 0 1 MON *")]
    [InlineData("0 MON 9 * * *")]
    [InlineData("0 0 12 * * * 2026")]
    [InlineData("0 0 12 * * * extra")]
    [InlineData("0 0 12 * * *-5")]
    [InlineData("*-5 * * * * *")]
    public void should_report_the_cron_names_the_scheduler_rejects(string cron)
    {
        _RuntimeAccepts(cron).Should().BeFalse("the scheduler is the reference for which names are valid");

        var diagnostics = _Diagnostics(_Job("billing.close-day", "CloseDay", $", Cron = \"{cron}\""));

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF003");
    }

    [Theory]
    [InlineData("0 0 9 * * FRI-MON")]
    [InlineData("0 0 9 * * 5-1")]
    public void should_report_a_reversed_range_whether_it_uses_names_or_numbers(string cron)
    {
        // The scheduler accepts a reversed range and silently runs it low to high, so the generator refuses it on
        // purpose rather than let "FRI-MON" mean Monday to Friday.
        _RuntimeAccepts(cron).Should().BeTrue("the refusal is a deliberate guard, not parity with the scheduler");

        var diagnostics = _Diagnostics(_Job("billing.close-day", "CloseDay", $", Cron = \"{cron}\""));

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF003");
    }

    [Theory]
    [InlineData("%Jobs:Daily")]
    [InlineData("%Jobs:Daily%")]
    public void should_defer_a_configuration_cron_to_startup(string cron)
    {
        var driver = JobGeneratorTestHelper.Run(
            _Usings + _Job("billing.close-day", "CloseDay", $", Cron = \"{cron}\""),
            out var diagnostics
        );

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        _GeneratedSource(driver).Should().Contain($"CronExpression = \"{cron}\"");
    }

    [Fact]
    public void should_record_a_valid_time_zone_on_the_registration()
    {
        var driver = JobGeneratorTestHelper.Run(
            _Usings + _Job("billing.close-day", "CloseDay", ", Cron = \"0 0 0 * * *\", TimeZone = \"Africa/Cairo\""),
            out var diagnostics
        );

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var generated = _GeneratedSource(driver);
        generated.Should().Contain("TimeZoneId = \"Africa/Cairo\"");
    }

    [Theory]
    [InlineData("public abstract class CloseDay : IJob", "HF007")]
    [InlineData("public sealed class CloseDay<T> : IJob", "HF007")]
    [InlineData("file sealed class CloseDay : IJob", "HF001")]
    public void should_report_a_job_class_that_generated_code_cannot_construct(string declaration, string id)
    {
        var diagnostics = _Diagnostics(
            $$"""
            [Job("billing.close-day")]
            {{declaration}}
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """
        );

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal(id);
    }

    [Fact]
    public void should_report_a_nested_job_class()
    {
        var diagnostics = _Diagnostics(
            """
            public static class Outer
            {
                [Job("billing.close-day")]
                public sealed class CloseDay : IJob
                {
                    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
            }
            """
        );

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF008");
    }

    [Fact]
    public void should_report_invalid_descriptor_metadata_before_emission()
    {
        var diagnostics = _Diagnostics(
            _Job("billing.broken", "Broken", ", Priority = (Headless.Jobs.JobPriority)999, MaxConcurrency = -1")
        );

        diagnostics.Select(diagnostic => diagnostic.Id).Should().BeEquivalentTo("HF012", "HF013");
        diagnostics.Should().OnlyContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void should_report_a_negative_cluster_concurrency_before_emission()
    {
        var diagnostics = _Diagnostics(_Job("billing.broken", "Broken", ", ClusterMaxConcurrency = -1"));

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF013");
    }

    [Fact]
    public void should_report_unknown_and_duplicate_middleware_declarations()
    {
        var driver = JobGeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            [assembly: JobScheduleMiddleware<ScheduleMiddleware>(Function = "missing")]
            [assembly: JobScheduleMiddleware<ScheduleMiddleware>]
            [assembly: JobScheduleMiddleware<ScheduleMiddleware>]

            public sealed class ScheduleMiddleware : IJobScheduleMiddleware
            {
                public ValueTask InvokeAsync(JobScheduleContext context, JobScheduleNext next, CancellationToken cancellationToken) => next(cancellationToken);
            }

            [Job("test.known")] public sealed class KnownJob : IJob { public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success); }
            """,
            out _
        );
        var result = driver.GetRunResult();
        var diagnostics = result.Diagnostics;

        diagnostics
            .Where(diagnostic => string.Equals(diagnostic.Id, "HF014", StringComparison.Ordinal))
            .Should()
            .ContainSingle()
            .Which.GetMessage()
            .Should()
            .Contain("declared in this assembly or a referenced one");
        diagnostics
            .Where(diagnostic => string.Equals(diagnostic.Id, "HF015", StringComparison.Ordinal))
            .Should()
            .ContainSingle();
        diagnostics
            .Where(diagnostic =>
                string.Equals(diagnostic.Id, "HF014", StringComparison.Ordinal)
                || string.Equals(diagnostic.Id, "HF015", StringComparison.Ordinal)
            )
            .Should()
            .OnlyContain(diagnostic => diagnostic.Location.SourceTree != null);

        var generated = _GeneratedSource(driver);
        generated.Should().NotContain("\"missing\"");
        _RegistrationLines(driver).Should().ContainSingle();
    }

    [Fact]
    public void should_emit_direct_deterministic_middleware_dispatch()
    {
        var sources = new (string Path, string Source)[]
        {
            (
                "zeta.cs",
                """
                using System.Threading;
                using System.Threading.Tasks;
                using Headless.Jobs;
                using Headless.Primitives;

                [assembly: JobScheduleMiddleware<Zeta>]
                [assembly: JobScheduleMiddleware<First>(Priority = -10)]

                public sealed class Zeta : IJobScheduleMiddleware { public ValueTask InvokeAsync(JobScheduleContext c, JobScheduleNext n, CancellationToken t) => n(t); }
                public sealed class First : IJobScheduleMiddleware { public ValueTask InvokeAsync(JobScheduleContext c, JobScheduleNext n, CancellationToken t) => n(t); }
                """
            ),
            (
                "alpha.cs",
                """
                using System.Threading;
                using System.Threading.Tasks;
                using Headless.Jobs;
                using Headless.Primitives;

                [assembly: JobScheduleMiddleware<Alpha>]
                [assembly: JobScheduleMiddleware<Last>(Priority = 10)]
                [assembly: JobExecuteMiddleware<ExecuteLast>(Priority = 20)]

                public sealed class Alpha : IJobScheduleMiddleware { public ValueTask InvokeAsync(JobScheduleContext c, JobScheduleNext n, CancellationToken t) => n(t); }
                public sealed class Last : IJobScheduleMiddleware { public ValueTask InvokeAsync(JobScheduleContext c, JobScheduleNext n, CancellationToken t) => n(t); }
                public sealed class ExecuteLast : IJobExecuteMiddleware { public ValueTask<Result> InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) => n(t); }
                """
            ),
        };

        var forward = JobGeneratorTestHelper.Run(sources, out var forwardDiagnostics);
        var reversed = JobGeneratorTestHelper.Run(
            sources.AsEnumerable().Reverse().ToArray(),
            out var reversedDiagnostics
        );

        forwardDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        reversedDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var forwardRegistrations = _RegistrationLines(forward);
        forwardRegistrations.Should().Equal(_RegistrationLines(reversed));
        forwardRegistrations
            .Select(line => line.Split(':')[1].Split('"')[0])
            .Should()
            .Equal("First", "Alpha", "Zeta", "Last", "ExecuteLast");

        var generated = _GeneratedSource(forward);
        generated
            .Should()
            .Contain(
                "static (context, next, cancellationToken) => global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Alpha>(context.Services).InvokeAsync(context, next, cancellationToken)"
            );
        generated.Should().NotContain("Assembly.Load");
        generated.Should().NotContain("Expression.Compile");
        generated.Should().NotContain("MethodInfo");
        generated.Should().NotContain("DynamicInvoke");
        generated.Should().NotContain("Activator.");
    }

    [Fact]
    public void should_preserve_interface_and_closed_generic_middleware_identities()
    {
        var driver = JobGeneratorTestHelper.Run(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Primitives;

            [assembly: JobScheduleMiddleware<IJobScheduleMiddleware>]
            [assembly: JobScheduleMiddleware<GenericMiddleware<First>>]
            [assembly: JobScheduleMiddleware<GenericMiddleware<Second>>]

            public sealed record First;
            public sealed record Second;

            public sealed class GenericMiddleware<T> : IJobScheduleMiddleware
            {
                public ValueTask InvokeAsync(JobScheduleContext context, JobScheduleNext next, CancellationToken cancellationToken) => next(cancellationToken);
            }
            """,
            out var compilationDiagnostics
        );

        compilationDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var registrations = _RegistrationLines(driver);
        registrations.Should().HaveCount(3);
        registrations
            .Should()
            .Contain(line => line.Contains(":Headless.Jobs.IJobScheduleMiddleware\"", StringComparison.Ordinal));
        registrations
            .Should()
            .Contain(line =>
                line.Contains("GenericMiddleware`1[Jobs.SourceGenerator.Tests:First]", StringComparison.Ordinal)
            );
        registrations
            .Should()
            .Contain(line =>
                line.Contains("GenericMiddleware`1[Jobs.SourceGenerator.Tests:Second]", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_enforce_stage_specific_middleware_constraints()
    {
        JobGeneratorTestHelper.Run(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Primitives;

            [assembly: JobScheduleMiddleware<ExecuteOnly>]
            [assembly: JobExecuteMiddleware<ScheduleOnly>]

            public sealed class ExecuteOnly : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken) => next(cancellationToken);
            }

            public sealed class ScheduleOnly : IJobScheduleMiddleware
            {
                public ValueTask InvokeAsync(JobScheduleContext context, JobScheduleNext next, CancellationToken cancellationToken) => next(cancellationToken);
            }
            """,
            out var compilationDiagnostics
        );

        compilationDiagnostics
            .Where(diagnostic => string.Equals(diagnostic.Id, "CS0311", StringComparison.Ordinal))
            .Should()
            .HaveCount(2);
        compilationDiagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should()
            .OnlyContain(diagnostic => string.Equals(diagnostic.Id, "CS0311", StringComparison.Ordinal));
    }

    [Fact]
    public void should_derive_class_target_and_reject_invalid_class_placement()
    {
        var driver = JobGeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            public sealed class ExecuteMiddleware : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken) => next(cancellationToken);
            }

            public sealed class ScheduleMiddleware : IJobScheduleMiddleware
            {
                public ValueTask InvokeAsync(JobScheduleContext context, JobScheduleNext next, CancellationToken cancellationToken) => next(cancellationToken);
            }

            [Job("invoice.create")]
            [JobScheduleMiddleware<ScheduleMiddleware>]
            [JobExecuteMiddleware<ExecuteMiddleware>]
            public sealed class Create : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            [JobExecuteMiddleware<ExecuteMiddleware>]
            public sealed class MissingJob;

            [Job("invoice.other")]
            [JobExecuteMiddleware<ExecuteMiddleware>(Function = "invoice.create")]
            public sealed class ExplicitLocalTarget : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """,
            out var compilationDiagnostics
        );
        compilationDiagnostics
            .Where(diagnostic =>
                !string.Equals(diagnostic.Id, "HF016", StringComparison.Ordinal)
                && !string.Equals(diagnostic.Id, "HF017", StringComparison.Ordinal)
            )
            .Should()
            .NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var diagnostics = driver.GetRunResult();

        diagnostics
            .Diagnostics.Where(diagnostic => string.Equals(diagnostic.Id, "HF016", StringComparison.Ordinal))
            .Should()
            .ContainSingle();
        diagnostics
            .Diagnostics.Where(diagnostic => string.Equals(diagnostic.Id, "HF017", StringComparison.Ordinal))
            .Should()
            .ContainSingle();
        var generated = _GeneratedSource(driver);
        generated
            .Should()
            .Contain(
                "catalog.AddScheduleMiddleware(\"Jobs.SourceGenerator.Tests:ScheduleMiddleware\", \"invoice.create\", 0"
            );
        generated
            .Should()
            .Contain(
                "catalog.AddExecuteMiddleware(\"Jobs.SourceGenerator.Tests:ExecuteMiddleware\", \"invoice.create\", 0"
            );
        generated
            .Should()
            .NotContain(
                "catalog.AddExecuteMiddleware(\"Jobs.SourceGenerator.Tests:ExecuteMiddleware\", \"invoice.other\""
            );
    }

    [Fact]
    public void should_validate_external_function_fallback_from_emitted_descriptor_metadata()
    {
        var producer = JobGeneratorTestHelper.EmitReference(
            "Producer.Jobs",
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            [Job("producer.run")]
            public sealed class ProducerJob : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """,
            out var producerDiagnostics
        );
        producerDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        var driver = JobGeneratorTestHelper.Run(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Primitives;

            [assembly: JobExecuteMiddleware<ExternalMiddleware>(Function = "producer.run")]

            public sealed class ExternalMiddleware : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken) => next(cancellationToken);
            }
            """,
            out var consumerDiagnostics,
            producer
        );

        consumerDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        JobGeneratorTestHelper
            .JobsSource(driver)
            .Should()
            .Contain(
                "catalog.AddExecuteMiddleware(\"Jobs.SourceGenerator.Tests:ExternalMiddleware\", \"producer.run\", 0"
            );
    }

    [Fact]
    public void should_register_assembly_middleware_that_targets_a_job_of_the_same_project()
    {
        var driver = JobGeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            [assembly: JobExecuteMiddleware<ExecuteMiddleware>(Function = "local.run")]

            public sealed class ExecuteMiddleware : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken) => next(cancellationToken);
            }

            [Job("local.run")]
            public sealed class LocalJob : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """,
            out var compilationDiagnostics
        );

        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        compilationDiagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        _RegistrationLines(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("catalog.AddExecuteMiddleware(")
            .And.Contain("\"local.run\", ");
    }

    [Fact]
    public void should_reject_inaccessible_class_local_middleware_without_emitting_broken_code()
    {
        var driver = JobGeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            [Job("private.run")]
            [JobExecuteMiddleware<PrivateJob.PrivateMiddleware>]
            public sealed class PrivateJob : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);

                private sealed class PrivateMiddleware : IJobExecuteMiddleware
                {
                    public ValueTask<Result> InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken) => next(cancellationToken);
                }
            }
            """,
            out var compilationDiagnostics
        );

        driver
            .GetRunResult()
            .Diagnostics.Where(diagnostic => string.Equals(diagnostic.Id, "HF019", StringComparison.Ordinal))
            .Should()
            .ContainSingle();
        compilationDiagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should()
            .OnlyContain(diagnostic => string.Equals(diagnostic.Id, "HF019", StringComparison.Ordinal));
        _RegistrationLines(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_reject_generic_middleware_with_inaccessible_type_argument_without_emitting_broken_code()
    {
        var driver = GeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            public sealed class GenericMiddleware<T> : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken) => next(cancellationToken);
            }

            file sealed class FileLocalArg;

            [Job("private.generic")]
            [JobExecuteMiddleware<GenericMiddleware<PrivateGenericJob.PrivateArg>>]
            [JobExecuteMiddleware<GenericMiddleware<FileLocalArg>>]
            public sealed class PrivateGenericJob : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);

                private sealed class PrivateArg;
            }
            """,
            out var compilationDiagnostics
        );

        driver
            .GetRunResult()
            .Diagnostics.Where(diagnostic => string.Equals(diagnostic.Id, "HF019", StringComparison.Ordinal))
            .Should()
            .HaveCount(2);
        compilationDiagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should()
            .OnlyContain(diagnostic => string.Equals(diagnostic.Id, "HF019", StringComparison.Ordinal));
        _RegistrationLines(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_disambiguate_colliding_generated_invoker_names()
    {
        _ = GeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            namespace A_B
            {
                [Job("jobs.first")]
                public sealed class C : IJob
                {
                    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
            }

            namespace A
            {
                [Job("jobs.second")]
                public sealed class B_C : IJob
                {
                    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
            }
            """,
            out var compilationDiagnostics
        );

        compilationDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    [InlineData("\" v1\"")]
    [InlineData("\"v1 \"")]
    [InlineData("\"v1\\n\"")]
    [InlineData("null!")]
    public void should_report_invalid_contract_version_on_job_attribute(string versionLiteral)
    {
        var diagnostics = _Diagnostics(_Job("billing.run", "RunJob", $", ContractVersion = {versionLiteral}"));

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF025");
    }

    [Fact]
    public void should_report_overlong_contract_version_on_job_attribute()
    {
        var tooLong = new string('v', 101);
        var diagnostics = _Diagnostics(_Job("billing.run", "RunJob", $", ContractVersion = \"{tooLong}\""));

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF025");
    }

    [Fact]
    public void should_report_duplicate_middleware_at_the_same_stable_source_location()
    {
        var sources = new (string Path, string Source)[]
        {
            (
                "a-first.cs",
                """
                using System.Threading;
                using System.Threading.Tasks;
                using Headless.Jobs;
                using Headless.Primitives;

                [assembly: JobScheduleMiddleware<ScheduleMiddleware>]

                public sealed class ScheduleMiddleware : IJobScheduleMiddleware
                {
                    public ValueTask InvokeAsync(JobScheduleContext context, JobScheduleNext next, CancellationToken cancellationToken) => next(cancellationToken);
                }
                """
            ),
            (
                "z-duplicate.cs",
                """
                using Headless.Jobs;
                using Headless.Primitives;

                [assembly: JobScheduleMiddleware<ScheduleMiddleware>]
                """
            ),
        };

        var forward = JobGeneratorTestHelper.Run(sources, out _).GetRunResult();
        var reversed = JobGeneratorTestHelper.Run(sources.AsEnumerable().Reverse().ToArray(), out _).GetRunResult();
        var forwardDuplicate = forward.Diagnostics.Single(diagnostic =>
            string.Equals(diagnostic.Id, "HF015", StringComparison.Ordinal)
        );
        var reversedDuplicate = reversed.Diagnostics.Single(diagnostic =>
            string.Equals(diagnostic.Id, "HF015", StringComparison.Ordinal)
        );

        forwardDuplicate.Location.SourceTree!.FilePath.Should().Be("z-duplicate.cs");
        reversedDuplicate.Location.SourceTree!.FilePath.Should().Be(forwardDuplicate.Location.SourceTree.FilePath);
        forwardDuplicate
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Be(reversedDuplicate.GetMessage(CultureInfo.InvariantCulture));
        _RegistrationLines(JobGeneratorTestHelper.Run(sources, out _)).Should().ContainSingle();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void should_reject_empty_external_function_fallback(string function)
    {
        var driver = JobGeneratorTestHelper.Run(
            $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Primitives;

            [assembly: JobExecuteMiddleware<ExecuteMiddleware>(Function = "{{function}}")]

            public sealed class ExecuteMiddleware : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken) => next(cancellationToken);
            }
            """,
            out _
        );

        driver
            .GetRunResult()
            .Diagnostics.Where(diagnostic => string.Equals(diagnostic.Id, "HF014", StringComparison.Ordinal))
            .Should()
            .ContainSingle();
        _RegistrationLines(driver).Should().BeEmpty();
    }

    [Theory]
    [InlineData("[assembly: JobScheduleMiddleware<Shop.Audit>]")]
    [InlineData("[assembly: JobExecuteMiddleware<Shop.Audit>]")]
    [InlineData("[assembly: JobExecuteMiddleware<Shop.Audit>]", "[JobExecuteMiddleware<Audit>]")]
    [InlineData("", "[JobScheduleMiddleware<Audit>]")]
    [InlineData("[assembly: JobScheduleMiddleware<Shop.Audit>, JobExecuteMiddleware<Shop.Audit>]")]
    [InlineData("[assembly: JobExecuteMiddleware<Shop.Audit>, JobExecuteMiddleware<Shop.Audit>(Priority = 5)]")]
    public void should_register_an_own_middleware_class_once_without_walking_its_dependencies(
        string onAssembly,
        string onJob = ""
    )
    {
        var driver = GeneratorTestHelper.Run(
            $$"""
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            {{onAssembly}}

            namespace Shop;

            public sealed class Pricing { private int _count; public int Next() => ++_count; }

            public sealed class Audit(Pricing pricing) : IJobScheduleMiddleware, IJobExecuteMiddleware
            {
                private int _count;
                public int Next() => ++_count + pricing.Next();
                public ValueTask InvokeAsync(JobScheduleContext c, JobScheduleNext n, CancellationToken t) => n(t);
                public ValueTask<Result> InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) => n(t);
            }

            {{onJob}}
            [Job("shop.close")]
            public sealed class CloseShop : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext c, CancellationToken t) => ValueTask.FromResult(Result.Success);
            }
            """,
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _MiddlewareClassRegistrations(driver).Should().Equal("global::Shop.Audit");
    }

    [Theory]
    [InlineData("Shop.IAudit", "public interface IAudit : IJobExecuteMiddleware;")]
    [InlineData("Auditing.Audit", "")]
    public void should_not_register_an_interface_or_a_middleware_from_another_project(
        string middleware,
        string declaration
    )
    {
        var auditing = JobGeneratorTestHelper.EmitReference(
            "Auditing",
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Primitives;

            namespace Auditing;

            public sealed class Audit : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) => n(t);
            }
            """,
            out var auditingDiagnostics
        );
        auditingDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        var driver = JobGeneratorTestHelper.Run(
            $$"""
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            [assembly: JobExecuteMiddleware<{{middleware}}>]

            namespace Shop;

            {{declaration}}

            [Job("shop.close")]
            public sealed class CloseShop : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext c, CancellationToken t) => ValueTask.FromResult(Result.Success);
            }
            """,
            out var compilation,
            auditing
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        _MiddlewareClassRegistrations(driver).Should().BeEmpty();
        _GeneratedSource(driver).Should().NotContain("TryAddScoped");
    }

    [Fact]
    public void should_not_register_a_middleware_that_only_a_tune_call_names()
    {
        var driver = GeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            namespace Shop;

            public sealed class Audit : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) => n(t);
            }

            [Job("shop.close")]
            public sealed class CloseShop : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext c, CancellationToken t) => ValueTask.FromResult(Result.Success);
            }

            public static class Setup
            {
                public static void Tune(JobsContributionBuilder jobs) =>
                    jobs.Tune("shop.close", job => job.UseExecuteMiddleware<Audit>());
            }
            """,
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _MiddlewareClassRegistrations(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_not_auto_register_an_abstract_own_middleware_class()
    {
        var driver = JobGeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            [assembly: JobExecuteMiddleware<Shop.AppExecuteMiddleware>]

            namespace Shop;

            public abstract class AppExecuteMiddleware : IJobExecuteMiddleware
            {
                public abstract ValueTask<Result> InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t);
            }

            public sealed class ConcreteExecuteMiddleware : AppExecuteMiddleware
            {
                public override ValueTask<Result> InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) => n(t);
            }

            [Job("shop.close")]
            public sealed class CloseShop : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext c, CancellationToken t) => ValueTask.FromResult(Result.Success);
            }
            """,
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        _MiddlewareClassRegistrations(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_accept_middleware_with_dynamic_type_argument()
    {
        var driver = JobGeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            [assembly: JobExecuteMiddleware<Shop.GenericExecuteMiddleware<List<dynamic>>>]

            namespace Shop;

            public sealed class GenericExecuteMiddleware<T> : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) => n(t);
            }

            [Job("shop.close")]
            public sealed class CloseShop : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext c, CancellationToken t) => ValueTask.FromResult(Result.Success);
            }
            """,
            out var diagnostics
        );

        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        diagnostics
            .Where(d =>
                d.Severity == DiagnosticSeverity.Error
                && d.Location.SourceTree?.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) is true
            )
            .Should()
            .BeEmpty();
        _MiddlewareClassRegistrations(driver)
            .Should()
            .Equal("global::Shop.GenericExecuteMiddleware<global::System.Collections.Generic.List<object>>");
    }

    [Fact]
    public void should_report_hf015_when_generic_middleware_duplicates_dynamic_and_object_type_arguments()
    {
        var driver = JobGeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            [assembly: JobExecuteMiddleware<Shop.GenericExecuteMiddleware<List<dynamic>>>]
            [assembly: JobExecuteMiddleware<Shop.GenericExecuteMiddleware<List<object>>>]

            namespace Shop;

            public sealed class GenericExecuteMiddleware<T> : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(
                    JobExecuteContext context,
                    JobExecuteNext next,
                    CancellationToken cancellationToken
                ) => next(cancellationToken);
            }

            [Job("shop.dynamic-dup")]
            public sealed class DynamicDupJob : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """,
            out var diagnostics
        );

        driver
            .GetRunResult()
            .Diagnostics.Should()
            .ContainSingle(diagnostic => string.Equals(diagnostic.Id, "HF015", StringComparison.Ordinal));
        diagnostics
            .Where(d =>
                d.Severity == DiagnosticSeverity.Error
                && d.Location.SourceTree?.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) is true
            )
            .Should()
            .BeEmpty();
        _MiddlewareClassRegistrations(driver)
            .Should()
            .Equal("global::Shop.GenericExecuteMiddleware<global::System.Collections.Generic.List<object>>");
    }

    [Theory]
    [InlineData(
        "file sealed record SyncArgs; [Job(\"shop.sync\")] public sealed class SyncJob : IJob<SyncArgs> { ValueTask<Result> IJob<SyncArgs>.ExecuteAsync(JobContext<SyncArgs> c, CancellationToken t) => default; }",
        "SyncArgs",
        true
    )]
    [InlineData(
        "[Job(\"shop.sync\")] public sealed class SyncJob : IJob<SyncJob.PrivateArgs> { private sealed record PrivateArgs; ValueTask<Result> IJob<PrivateArgs>.ExecuteAsync(JobContext<PrivateArgs> c, CancellationToken t) => default; }",
        "PrivateArgs",
        false
    )]
    [InlineData(
        "[Job(\"shop.sync\")] public sealed class SyncJob : IJob<System.Collections.Generic.List<SyncJob.PrivateArgs>> { private sealed record PrivateArgs; ValueTask<Result> IJob<System.Collections.Generic.List<PrivateArgs>>.ExecuteAsync(JobContext<System.Collections.Generic.List<PrivateArgs>> c, CancellationToken t) => default; }",
        "PrivateArgs",
        false
    )]
    public void should_report_hf001_for_inaccessible_job_argument_type(
        string source,
        string expectedType,
        bool hasUserError
    )
    {
        var driver = JobGeneratorTestHelper.Run(_Usings + source, out var diagnostics);

        driver
            .GetRunResult()
            .Diagnostics.Should()
            .ContainSingle(diagnostic => string.Equals(diagnostic.Id, "HF001", StringComparison.Ordinal))
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain(expectedType);
        diagnostics
            .Where(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error
                && !string.Equals(diagnostic.Id, "HF001", StringComparison.Ordinal)
                && (
                    !hasUserError
                    || diagnostic.Location.SourceTree?.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) is true
                )
            )
            .Should()
            .BeEmpty();
        _GeneratedSource(driver).Should().NotContain("SyncJob");
    }

    [Fact]
    public void should_report_hf001_for_cross_assembly_protected_internal_job_argument_type()
    {
        var shared = JobGeneratorTestHelper.EmitReference(
            "SharedContracts",
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            namespace SharedContracts;

            public abstract class BaseJobHost : IJob<BaseJobHost.SecretArgs>
            {
                protected internal sealed record SecretArgs(int Id);

                ValueTask<Result> IJob<SecretArgs>.ExecuteAsync(JobContext<SecretArgs> c, CancellationToken t) => ValueTask.FromResult(Result.Success);
            }
            """,
            out var sharedDiagnostics,
            module: ""
        );
        sharedDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        var driver = JobGeneratorTestHelper.Run(
            """
            using Headless.Jobs;
            using Headless.Primitives;
            using SharedContracts;

            namespace Shop;

            [Job("shop.secret")]
            public sealed class SecretJob : BaseJobHost;
            """,
            out var diagnostics,
            shared
        );

        driver
            .GetRunResult()
            .Diagnostics.Should()
            .ContainSingle(diagnostic => string.Equals(diagnostic.Id, "HF001", StringComparison.Ordinal))
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("SecretArgs");
        diagnostics
            .Where(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error
                && !string.Equals(diagnostic.Id, "HF001", StringComparison.Ordinal)
            )
            .Should()
            .BeEmpty();
        _GeneratedSource(driver).Should().NotContain("SecretJob");
    }

    private const string _Usings = """
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;
        using Headless.Primitives;

        namespace Jobs.SourceGenerator.Tests;

        """;

    private static string _Job(string identity, string className, string extra = "") => $$"""
        [Job({{SymbolDisplay.FormatLiteral(identity, quote: true)}}{{extra}})]
        public sealed class {{className}} : IJob
        {
            public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
        }
        """;

    private static ImmutableArray<Diagnostic> _Diagnostics(string source) =>
        JobGeneratorTestHelper.Run(_Usings + source).GetRunResult().Diagnostics;

    // The scheduler parses with NCrontab in seconds-first mode, so the generator's verdict must match it.
    private static bool _RuntimeAccepts(string cron) =>
        CrontabSchedule.TryParse(cron, new CrontabSchedule.ParseOptions { IncludingSeconds = true }) is not null;

    private static string _GeneratedSource(GeneratorDriver driver) => JobGeneratorTestHelper.JobsSource(driver);

    private static string[] _RegistrationLines(GeneratorDriver driver)
    {
        return
        [
            .. _GeneratedSource(driver)
                .Split('\n')
                .Where(line =>
                    line.Contains("Middleware(", StringComparison.Ordinal)
                    && line.Contains("catalog.Add", StringComparison.Ordinal)
                )
                .Select(line => line.Trim()),
        ];
    }

    private static string[] _MiddlewareClassRegistrations(GeneratorDriver driver) =>
        [.. _ScopedDescriptor.Matches(_GeneratedSource(driver)).Select(match => match.Groups["type"].Value)];

    [GeneratedRegex(
        @"TryAddScoped<(?<type>.+), \k<type>>\(services\)",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _ScopedDescriptor { get; }
}
