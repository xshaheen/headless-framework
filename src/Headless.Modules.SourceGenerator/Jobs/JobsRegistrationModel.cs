// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Jobs;

/// <summary>The complete input of the emitter for one assembly. Contains no locations or diagnostics.</summary>
internal sealed record JobsRegistrationModel(
    string AssemblyName,
    EquatableArray<JobModel> Jobs,
    EquatableArray<MiddlewareRegistrationModel> Middleware
);

/// <summary>
/// The combined outcome for one assembly. <see cref="Model"/> is <see langword="null"/> when the assembly declares neither
/// a job nor middleware. One that breaks a rule still has a model, without what broke the rule, so the project keeps its
/// module and the rule is the only error to fix.
/// </summary>
internal sealed record JobsGenerationResult(JobsRegistrationModel? Model, EquatableArray<DiagnosticInfo> Diagnostics)
{
    public static JobsGenerationResult Empty { get; } = new(Model: null, EquatableArray<DiagnosticInfo>.Empty);
}
