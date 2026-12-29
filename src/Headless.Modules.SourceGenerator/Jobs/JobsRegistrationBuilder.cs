// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Jobs;

/// <summary>
/// Combines the per-declaration results of one assembly into the emission model and the full diagnostic set. Only
/// cross-declaration rules live here: collisions, middleware target resolution, and duplicate middleware.
/// </summary>
internal static class JobsRegistrationBuilder
{
    public static JobsGenerationResult Build(
        EquatableArray<JobResult> jobs,
        EquatableArray<MiddlewareResult> middleware,
        EquatableArray<string> referencedFunctions,
        string assemblyName
    )
    {
        // An assembly that declares nothing adds nothing to the module.
        if (jobs.Count == 0 && middleware.Count == 0)
        {
            return JobsGenerationResult.Empty;
        }

        // A collision makes every generated lookup ambiguous, so it is reported alone and no job is registered.
        var collisions = _FindCollisions(jobs);
        if (collisions.Count > 0)
        {
            return new(
                new JobsRegistrationModel(
                    assemblyName,
                    EquatableArray<JobModel>.Empty,
                    EquatableArray<MiddlewareRegistrationModel>.Empty
                ),
                collisions.ToEquatableArray()
            );
        }

        var diagnostics = new List<DiagnosticInfo>();
        foreach (var job in jobs)
        {
            diagnostics.AddRange(job.Diagnostics);
            if (job.UnresolvedDependency is { } unresolvedDependency)
            {
                diagnostics.Add(unresolvedDependency);
            }
        }

        var jobModels = _DisambiguateInvokerNames(jobs.Where(job => job.Job is not null).Select(job => job.Job!))
            .ToEquatableArray();
        var registrations = _ResolveMiddleware(jobs, middleware, referencedFunctions, assemblyName, diagnostics);

        return new(
            new JobsRegistrationModel(assemblyName, jobModels, registrations),
            diagnostics.Distinct().ToEquatableArray()
        );
    }

    /// <summary>
    /// Ensures every generated invoker method name is unique within the assembly even when two different
    /// namespace/type combinations flatten to the same identifier (for example <c>A_B.C</c> and <c>A.B_C</c>).
    /// </summary>
    private static List<JobModel> _DisambiguateInvokerNames(IEnumerable<JobModel> jobs)
    {
        var ordered = jobs.OrderBy(x => x.TypeName, StringComparer.Ordinal).ToList();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<JobModel>(ordered.Count);

        foreach (var job in ordered)
        {
            var candidate = job.InvokerName;
            if (!used.Add(candidate))
            {
                var suffix = 2;
                do
                {
                    candidate = $"{job.InvokerName}_{suffix.ToString(CultureInfo.InvariantCulture)}";
                    suffix++;
                } while (!used.Add(candidate));
            }

            result.Add(
                string.Equals(candidate, job.InvokerName, StringComparison.Ordinal)
                    ? job
                    : job with
                    {
                        InvokerName = candidate,
                    }
            );
        }

        return result;
    }

    /// <summary>
    /// Finds identities and argument types declared by more than one job. Scheduling resolves a job from its argument
    /// type, so a shared argument type is as ambiguous as a shared identity.
    /// </summary>
    private static List<DiagnosticInfo> _FindCollisions(EquatableArray<JobResult> jobs)
    {
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var argsTypes = new HashSet<string>(StringComparer.Ordinal);
        var collisions = new List<DiagnosticInfo>();

        // Source order is not stable across partial edits, so the second declaration is chosen by location.
        foreach (
            var result in jobs.OrderBy(x => x.AttributeLocation?.FilePath ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(x => x.AttributeLocation?.TextSpan.Start ?? 0)
        )
        {
            if (HandlerIdentity.IsValid(result.Identity) && !identities.Add(result.Identity!))
            {
                collisions.Add(
                    new(
                        DiagnosticDescriptors.DuplicateJobIdentity,
                        result.AttributeLocation,
                        new EquatableArray<string>([result.Identity!])
                    )
                );
            }

            if (result.ArgsTypeName is { } argsType && !argsTypes.Add(argsType))
            {
                collisions.Add(
                    new(
                        DiagnosticDescriptors.DuplicateArgumentType,
                        result.AttributeLocation,
                        new EquatableArray<string>([argsType])
                    )
                );
            }
        }

        return collisions;
    }

    private static EquatableArray<MiddlewareRegistrationModel> _ResolveMiddleware(
        EquatableArray<JobResult> jobs,
        EquatableArray<MiddlewareResult> middleware,
        EquatableArray<string> referencedFunctions,
        string assemblyName,
        List<DiagnosticInfo> diagnostics
    )
    {
        var ownFunctions = new HashSet<string?>(jobs.Select(x => x.Identity), StringComparer.Ordinal);
        var referenced = new HashSet<string>(referencedFunctions, StringComparer.Ordinal);
        var candidates = new List<MiddlewareDeclarationModel>();

        // Assembly placement first, matching the order declarations are listed on the assembly symbol.
        foreach (var declaration in middleware.SelectMany(x => x.Declarations).OrderBy(x => x.Placement))
        {
            if (declaration is { Placement: MiddlewarePlacement.Assembly, Function: { } target })
            {
                if (ownFunctions.Contains(target))
                {
                    diagnostics.Add(
                        new(
                            DiagnosticDescriptors.LocalAssemblyMiddlewareTarget,
                            declaration.Location,
                            new EquatableArray<string>([target])
                        )
                    );
                    continue;
                }

                if (!referenced.Contains(target))
                {
                    diagnostics.Add(
                        new(
                            DiagnosticDescriptors.UnknownMiddlewareTarget,
                            declaration.Location,
                            new EquatableArray<string>([target])
                        )
                    );
                    continue;
                }
            }

            if (!declaration.IsAccessible)
            {
                diagnostics.Add(
                    new(
                        DiagnosticDescriptors.InaccessibleMiddlewareType,
                        declaration.Location,
                        new EquatableArray<string>([declaration.TypeDisplayName])
                    )
                );
                continue;
            }

            if (!declaration.ImplementsInterface)
            {
                // The generic attribute constraint already reports the actionable compiler diagnostic.
                continue;
            }

            candidates.Add(declaration);
        }

        foreach (var result in middleware)
        {
            diagnostics.AddRange(result.Diagnostics);
        }

        var registrations = new List<MiddlewareRegistrationModel>();
        var seen = new HashSet<(bool IsSchedule, string? Function, int Priority, string Identity)>();
        foreach (
            var candidate in candidates
                .OrderBy(x => x.IsSchedule ? 0 : 1)
                .ThenBy(x => x.Function, StringComparer.Ordinal)
                .ThenBy(x => x.Priority)
                .ThenBy(x => x.TypeIdentity, StringComparer.Ordinal)
                .ThenBy(x => x.Location?.FilePath ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(x => x.Location?.TextSpan.Start ?? 0)
        )
        {
            var identity = $"{assemblyName}:{candidate.TypeIdentity}";
            if (!seen.Add((candidate.IsSchedule, candidate.Function, candidate.Priority, identity)))
            {
                diagnostics.Add(
                    new(
                        DiagnosticDescriptors.DuplicateMiddleware,
                        candidate.Location,
                        new EquatableArray<string>([identity])
                    )
                );
                continue;
            }

            registrations.Add(
                new(
                    candidate.TypeName,
                    identity,
                    candidate.Function,
                    candidate.Priority,
                    candidate.IsSchedule,
                    candidate.IsOwnClass
                )
            );
        }

        return registrations.ToEquatableArray();
    }
}
