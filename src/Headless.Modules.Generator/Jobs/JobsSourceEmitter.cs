// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using Headless.Generators;

namespace Headless.Modules.Generator.Jobs;

#pragma warning disable MA0076 // Generated source lines are clearer as interpolated templates.

/// <summary>
/// Writes the jobs part of the module from a <see cref="JobsRegistrationModel"/>. This is the section's only emit path.
/// </summary>
internal static class JobsSourceEmitter
{
    public const string SectionName = "Jobs";

    private const string _Jobs = "global::Headless.Jobs.";
    private const string _Module = _Jobs + "IJobsModule";
    private const string _Catalog = _Jobs + "JobsCatalogBuilder";
    private const string _Dictionary = "global::System.Collections.Generic.Dictionary<string, ";
    private const string _Task = "global::System.Threading.Tasks.Task";
    private const string _DependencyInjection = "global::Microsoft.Extensions.DependencyInjection.";

    public static string Emit(ModuleTarget module, JobsRegistrationModel model)
    {
        var jobs = _OrderedByIdentity(model.Jobs).ToList();
        var writer = ModuleSource.OpenSection(module, SectionName, _Module);

        _WriteMiddlewareClasses(writer, model);
        writer.AppendLine(
            $"{_Jobs}JobsContributionExtensions.ConfigureJobs(services, static jobs => jobs.AddModule<{module.Name}>());"
        );
        writer.CloseBracket();

        // The module is one class, so every member name carries the section's own word.
        var members = new List<Action<SourceCodeBuilder>>
        {
            w => _WriteRegister(w, model, jobs),
            w => _WriteDescriptorRegistration(w, jobs),
            w => _WriteRequestTypeRegistration(w, jobs),
        };
        foreach (var job in jobs)
        {
            members.Add(w => _WriteInvoker(w, job));
        }

        foreach (var member in members)
        {
            writer.NewLine();
            member(writer);
        }

        return ModuleSource.CloseSection(writer, module);
    }

    /// <summary>
    /// Registers the middleware classes of the project that an attribute names, as scoped. A class that somebody registered
    /// by hand keeps its lifetime, and the constructor of a middleware is never read: the container reports a dependency
    /// that nobody registered when the pipeline asks for the middleware.
    /// </summary>
    private static void _WriteMiddlewareClasses(SourceCodeBuilder writer, JobsRegistrationModel model)
    {
        var classes = model
            .Middleware.Where(entry => entry.IsOwnClass)
            .Select(entry => entry.TypeName)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (classes.Count == 0)
        {
            return;
        }

        writer.AppendLine("global::Headless.Hosting.ModuleServices.AddMissing(");
        writer.AppendLine("    services,");

        for (var index = 0; index < classes.Count; index++)
        {
            var type = classes[index];
            writer.AppendLine(
                $"    {_DependencyInjection}ServiceDescriptor.Scoped<{type}, {type}>(){(index == classes.Count - 1 ? "" : ",")}"
            );
        }

        writer.AppendLine(");");
    }

    /// <summary>One fact per registered job, which the build of a referencing project reads.</summary>
    public static EquatableArray<ModuleFact> Facts(JobsRegistrationModel model) =>
        _OrderedByIdentity(model.Jobs)
            .Select(job => new ModuleFact(
                SourceGeneratorConstants.FactKind,
                job.TypeName,
                job.Identity,
                job.ArgsTypeName
            ))
            .ToEquatableArray();

    private static void _WriteRegister(SourceCodeBuilder writer, JobsRegistrationModel model, List<JobModel> jobs)
    {
        writer.AppendLine($"static void {_Module}.Register({_Catalog} catalog)");
        writer.OpenBracket();

        if (jobs.Count > 0)
        {
            writer.AppendLine($"var functions = new {_Dictionary}{_Jobs}JobFunctionRegistration>({jobs.Count});");
            foreach (var job in jobs)
            {
                _WriteJobRegistration(writer, job);
            }

            writer.AppendLine("catalog.AddFunctions(functions);");
        }

        writer.AppendLine("RegisterJobRequestTypes(catalog);");
        writer.AppendLine("RegisterJobDescriptors(catalog);");
        foreach (var entry in model.Middleware)
        {
            var function = entry.Function is null ? "null" : HandlerSource.Literal(entry.Function);
            var registrationMethod = entry.IsSchedule ? "AddScheduleMiddleware" : "AddExecuteMiddleware";
            writer.AppendLine(
                $"catalog.{registrationMethod}({HandlerSource.Literal(entry.Identity)}, {function}, {entry.Priority}, static (context, next, cancellationToken) => {_DependencyInjection}ServiceProviderServiceExtensions.GetRequiredService<{entry.TypeName}>(context.Services).InvokeAsync(context, next, cancellationToken));"
            );
        }

        writer.CloseBracket();
    }

    private static void _WriteJobRegistration(SourceCodeBuilder writer, JobModel job)
    {
        // Bind to the named JobFunctionRegistration record rather than a positional tuple so new per-job knobs stay
        // additive for already-generated code.
        var registration = new StringBuilder()
            .Append("functions.Add(")
            .Append(HandlerSource.Literal(job.Identity))
            .Append(", new " + _Jobs + "JobFunctionRegistration { CronExpression = ")
            .Append(HandlerSource.Literal(job.CronExpression ?? string.Empty))
            .Append(", Priority = (" + _Jobs + "JobPriority)")
            .Append(job.Priority.ToString(CultureInfo.InvariantCulture))
            .Append(", Delegate = ")
            .Append(job.InvokerName)
            .Append(", MaxConcurrency = ")
            .Append(job.MaxConcurrency.ToString(CultureInfo.InvariantCulture))
            .Append(", JobType = typeof(")
            .Append(job.TypeName)
            .Append(')');

        if (job.ClusterMaxConcurrency > 0)
        {
            registration
                .Append(", ClusterMaxConcurrency = ")
                .Append(job.ClusterMaxConcurrency.ToString(CultureInfo.InvariantCulture));
        }

        if (job.TimeZone is not null)
        {
            registration.Append(", TimeZoneId = ").Append(HandlerSource.Literal(job.TimeZone));
        }

        if (job.Culture is not null)
        {
            registration.Append(", Culture = ").Append(HandlerSource.Literal(job.Culture));
        }

        if (job.UICulture is not null)
        {
            registration.Append(", UICulture = ").Append(HandlerSource.Literal(job.UICulture));
        }

        registration.Append(_RecoveryKnobs(job));

        if (job.TimeoutSeconds is { } timeoutSeconds)
        {
            registration.Append(
                timeoutSeconds == 0
                    ? ", ExecutionTimeout = global::System.TimeSpan.Zero"
                    : $", ExecutionTimeout = global::System.TimeSpan.FromSeconds({timeoutSeconds.ToString(CultureInfo.InvariantCulture)})"
            );
        }

        // A factory, not the Type, so the runtime never constructs the policy through reflection.
        if (job.FailurePolicyTypeName is { } policyTypeName)
        {
            registration.Append(", FailurePolicy = static () => new ").Append(policyTypeName).Append("()");
        }

        if (job.RequestJsonSchema is { } schema)
        {
            registration.Append(", RequestJsonSchema = ").Append(HandlerSource.Literal(schema));
        }

        if (job.RequestExampleJson is { } example)
        {
            registration.Append(", RequestExampleJson = ").Append(HandlerSource.Literal(example));
        }

        registration.Append(" });");
        writer.AppendLine(registration.ToString());
    }

    /// <summary>
    /// Emits a recovery knob only when the attribute set it. Emitting an unset knob would pin every definition to the
    /// framework default at creation and make the scheduler-wide setting unreachable.
    /// </summary>
    private static string _RecoveryKnobs(JobModel job)
    {
        var knobs = new StringBuilder();
        if (job.OnMissedRun is { } onMissedRun)
        {
            knobs
                .Append(", OnMissedRun = (" + _Jobs + "MissedRunPolicy)")
                .Append(onMissedRun.ToString(CultureInfo.InvariantCulture));
        }

        if (job.MissedRunGraceSeconds is { } graceSeconds)
        {
            knobs.Append(", MissedRunGraceSeconds = ").Append(graceSeconds.ToString(CultureInfo.InvariantCulture));
        }

        if (job.OnOverlap is { } onOverlap)
        {
            knobs
                .Append(", OnOverlap = (" + _Jobs + "CronOverlapPolicy)")
                .Append(onOverlap.ToString(CultureInfo.InvariantCulture));
        }

        return knobs.ToString();
    }

    /// <summary>
    /// Emits the typed invoker for one job: it builds the job from the run's scope, so constructor dependencies
    /// resolve like any scoped service, calls <c>ExecuteAsync</c> through the job interface so an explicit
    /// implementation works too, and releases the instance it created.
    /// </summary>
    private static void _WriteInvoker(SourceCodeBuilder writer, JobModel job)
    {
        writer.AppendLine(
            $"private static async {_Task} {job.InvokerName}(global::System.IServiceProvider serviceProvider, {_Jobs}JobContext context, global::System.Threading.CancellationToken cancellationToken)"
        );
        writer.OpenBracket();

        string contextExpression;
        string jobInterface;
        if (job.HasArgs)
        {
            writer.AppendLine(
                $"var request = await {_Jobs}JobsRequestProvider.GetRequestAsync<{job.ArgsTypeName}>(context, cancellationToken).ConfigureAwait(false);"
            );
            contextExpression = $"new {_Jobs}JobContext<{job.ArgsTypeName}>(context, request)";
            jobInterface = $"{_Jobs}IJob<{job.ArgsTypeName}>";
        }
        else
        {
            contextExpression = "context";
            jobInterface = _Jobs + "IJob";
        }

        writer.AppendHandlerInstance(
            job.Disposal,
            "job",
            $"{_DependencyInjection}ActivatorUtilities.CreateInstance<{job.TypeName}>(serviceProvider)",
            "global::System.Threading.Tasks.TaskAsyncEnumerableExtensions.ConfigureAwait(job, false)",
            w => _WriteExecute(w, jobInterface, contextExpression)
        );

        writer.CloseBracket();
    }

    private static void _WriteExecute(SourceCodeBuilder writer, string jobInterface, string contextExpression) =>
        writer.AppendLine(
            $"await (({jobInterface})job).ExecuteAsync({contextExpression}, cancellationToken).ConfigureAwait(false);"
        );

    private static void _WriteDescriptorRegistration(SourceCodeBuilder writer, List<JobModel> jobs)
    {
        writer.AppendLine($"private static void RegisterJobDescriptors({_Catalog} catalog)");
        writer.OpenBracket();

        if (jobs.Count > 0)
        {
            writer.AppendLine($"var descriptors = new {_Dictionary}{_Jobs}JobFunctionDescriptor>({jobs.Count});");
            foreach (var job in jobs)
            {
                var identity = HandlerSource.Literal(job.Identity);
                var argsType = job.ArgsTypeName is null ? "null" : $"typeof({job.ArgsTypeName})";
                writer.AppendLine(
                    $"descriptors.Add({identity}, new {_Jobs}JobFunctionDescriptor({identity}, {argsType}, {HandlerSource.Literal(job.CronExpression ?? string.Empty)}, ({_Jobs}JobPriority){job.Priority.ToString(CultureInfo.InvariantCulture)}, {job.MaxConcurrency.ToString(CultureInfo.InvariantCulture)}, {HandlerSource.Literal(job.ContractVersion)}));"
                );
            }

            writer.AppendLine("catalog.AddDescriptors(descriptors);");
        }

        writer.CloseBracket();
    }

    private static void _WriteRequestTypeRegistration(SourceCodeBuilder writer, List<JobModel> jobs)
    {
        var typedJobs = jobs.Where(job => job.HasArgs).ToList();

        writer.AppendLine($"private static void RegisterJobRequestTypes({_Catalog} catalog)");
        writer.OpenBracket();

        if (typedJobs.Count > 0)
        {
            writer.AppendLine(
                $"var requestTypes = new {_Dictionary}(string, global::System.Type)>({typedJobs.Count});"
            );
            foreach (var job in typedJobs)
            {
                var typeName = job.ArgsTypeName;
                writer.AppendLine(
                    $"requestTypes.Add({HandlerSource.Literal(job.Identity)}, (typeof({typeName}).FullName, typeof({typeName})));"
                );
            }

            writer.AppendLine("catalog.AddRequestTypes(requestTypes);");
        }

        writer.CloseBracket();
    }

    private static IEnumerable<JobModel> _OrderedByIdentity(EquatableArray<JobModel> jobs) =>
        jobs.OrderBy(job => job.Identity, StringComparer.Ordinal);
}

#pragma warning restore MA0076
