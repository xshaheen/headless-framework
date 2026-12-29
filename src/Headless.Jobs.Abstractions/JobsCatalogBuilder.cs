// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Collects one host's generated job registrations while its job registry is built. Each generated
/// <see cref="IJobsModule"/> writes its functions, argument types, descriptors, and middleware here.
/// </summary>
/// <remarks>
/// A builder exists only while one host's registry is being built and is discarded when that registry freezes, so
/// generated registrations never reach process-wide state. Every entry remembers the module that added it, which lets a
/// cross-module conflict name both modules.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class JobsCatalogBuilder
{
    /// <summary>The source of every entry the framework registers itself rather than through a generated module.</summary>
    internal const string FrameworkSource = "Headless.Jobs";

    private readonly List<(string Source, string Name, JobFunctionRegistration Registration)> _functions = [];
    private readonly List<(string Source, string Name, (string, Type) RequestType)> _requestTypes = [];
    private readonly List<(string Source, string Name, JobFunctionDescriptor Descriptor)> _descriptors = [];
    private readonly List<JobScheduleMiddlewareRegistration> _schedule = [];
    private readonly List<JobExecuteMiddlewareRegistration> _execute = [];
    private string _source = FrameworkSource;

    internal JobsCatalogBuilder() { }

    /// <summary>The added registrations, each with the module that added it.</summary>
    internal IReadOnlyList<(string Source, string Name, JobFunctionRegistration Registration)> Functions => _functions;

    /// <summary>The added argument types, each with the module that added it.</summary>
    internal IReadOnlyList<(string Source, string Name, (string, Type) RequestType)> RequestTypes => _requestTypes;

    /// <summary>The added descriptors, each with the module that added it.</summary>
    internal IReadOnlyList<(string Source, string Name, JobFunctionDescriptor Descriptor)> Descriptors => _descriptors;

    /// <summary>The added schedule middleware.</summary>
    internal IReadOnlyList<JobScheduleMiddlewareRegistration> ScheduleMiddleware => _schedule;

    /// <summary>The added execute middleware.</summary>
    internal IReadOnlyList<JobExecuteMiddlewareRegistration> ExecuteMiddleware => _execute;

    /// <summary>Adds generated job registrations, keyed by job identity.</summary>
    /// <param name="functions">The registrations to add.</param>
    /// <exception cref="ArgumentNullException"><paramref name="functions"/> is <see langword="null"/>.</exception>
    public void AddFunctions(IDictionary<string, JobFunctionRegistration> functions)
    {
        Argument.IsNotNull(functions);
        _functions.AddRange(functions.Select(entry => (_source, entry.Key, entry.Value)));
    }

    /// <summary>Adds generated argument types, keyed by job identity.</summary>
    /// <param name="requestTypes">The argument type names and types to add.</param>
    /// <exception cref="ArgumentNullException"><paramref name="requestTypes"/> is <see langword="null"/>.</exception>
    public void AddRequestTypes(IDictionary<string, (string, Type)> requestTypes)
    {
        Argument.IsNotNull(requestTypes);
        _requestTypes.AddRange(requestTypes.Select(entry => (_source, entry.Key, entry.Value)));
    }

    /// <summary>Adds generated descriptors, keyed by job identity.</summary>
    /// <param name="descriptors">The descriptors to add.</param>
    /// <exception cref="ArgumentNullException"><paramref name="descriptors"/> is <see langword="null"/>.</exception>
    public void AddDescriptors(IDictionary<string, JobFunctionDescriptor> descriptors)
    {
        Argument.IsNotNull(descriptors);
        _descriptors.AddRange(descriptors.Select(entry => (_source, entry.Key, entry.Value)));
    }

    /// <summary>Adds one generated schedule middleware declaration.</summary>
    /// <param name="identity">The stable middleware identity that breaks priority ties.</param>
    /// <param name="function">The job identity the middleware is limited to, or <see langword="null"/> for every job.</param>
    /// <param name="priority">Ordering priority; lower values run first.</param>
    /// <param name="dispatch">Resolves and invokes the middleware.</param>
    /// <exception cref="ArgumentNullException"><paramref name="identity"/> or <paramref name="dispatch"/> is <see langword="null"/>.</exception>
    public void AddScheduleMiddleware(
        string identity,
        string? function,
        int priority,
        JobScheduleMiddlewareDispatch dispatch
    )
    {
        Argument.IsNotNull(identity);
        Argument.IsNotNull(dispatch);
        _schedule.Add(new(identity, function, priority, dispatch));
    }

    /// <summary>Adds one generated execute middleware declaration.</summary>
    /// <param name="identity">The stable middleware identity that breaks priority ties.</param>
    /// <param name="function">The job identity the middleware is limited to, or <see langword="null"/> for every job.</param>
    /// <param name="priority">Ordering priority; lower values run first.</param>
    /// <param name="dispatch">Resolves and invokes the middleware.</param>
    /// <exception cref="ArgumentNullException"><paramref name="identity"/> or <paramref name="dispatch"/> is <see langword="null"/>.</exception>
    public void AddExecuteMiddleware(
        string identity,
        string? function,
        int priority,
        JobExecuteMiddlewareDispatch dispatch
    )
    {
        Argument.IsNotNull(identity);
        Argument.IsNotNull(dispatch);
        _execute.Add(new(identity, function, priority, dispatch));
    }

    /// <summary>Runs one module's generated registration, attributing its entries to the module.</summary>
    internal void AddModule(Type moduleType, Action<JobsCatalogBuilder> register)
    {
        _source = moduleType.FullName ?? moduleType.Name;
        try
        {
            register(this);
        }
        finally
        {
            _source = FrameworkSource;
        }
    }
}
