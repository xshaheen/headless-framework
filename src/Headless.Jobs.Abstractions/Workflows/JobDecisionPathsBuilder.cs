// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Declares the named paths of a workflow decider inside
/// <see cref="JobWorkflowNodeBuilder.Decide(Action{JobDecisionPathsBuilder})"/>. Each declared path is either a
/// continuation tree authored via <see cref="Path(JobDecisionPath, Action{JobDecisionPathBuilder})"/> or an empty path
/// authored via <see cref="Path(JobDecisionPath)"/> that ends that line of the workflow.
/// </summary>
[PublicAPI]
public sealed class JobDecisionPathsBuilder
{
    private readonly JobWorkflowBuilder _owner;
    private readonly HashSet<string> _declaredNames = [with(StringComparer.Ordinal)];
    private readonly List<(JobDecisionPath Path, JobWorkflowNodeBuilder? Root)> _entries = [];
    private bool _closed;

    internal JobDecisionPathsBuilder(JobWorkflowBuilder owner)
    {
        _owner = owner;
    }

    internal IReadOnlyList<(JobDecisionPath Path, JobWorkflowNodeBuilder? Root)> Entries => _entries;

    internal void Close() => _closed = true;

    /// <summary>
    /// Declares an empty decision path with no continuation steps; selecting <paramref name="path"/> ends that line
    /// of the workflow and prunes every other declared path.
    /// </summary>
    /// <param name="path">The validated decision path contract.</param>
    /// <returns>This builder, for declaring additional paths.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="path"/> was already declared on this decider, <c>Decide(...)</c> has completed, or the owning
    /// workflow has already been built.
    /// </exception>
    public JobDecisionPathsBuilder Path(JobDecisionPath path)
    {
        _EnsureOpen();
        Argument.IsNotNull(path);
        var validated = JobContract.ValidateName(path.Name);

        if (!_declaredNames.Add(validated))
        {
            throw new InvalidOperationException(
                $"Duplicate decision path '{validated}'; each path name may be declared once per decider."
            );
        }

        _entries.Add((path, null));
        return this;
    }

    /// <summary>
    /// Declares a decision path whose continuation steps are authored through <paramref name="configure"/>. The first
    /// <c>Then</c> call inside <paramref name="configure"/> creates the path root.
    /// </summary>
    /// <param name="path">The validated decision path contract.</param>
    /// <param name="configure">Authors the path root and any downstream steps.</param>
    /// <returns>This builder, for declaring additional paths.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="path"/> or <paramref name="configure"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="path"/> was already declared on this decider, <paramref name="configure"/> added no step,
    /// <c>Decide(...)</c> has completed, or the owning workflow has already been built.
    /// </exception>
    public JobDecisionPathsBuilder Path(JobDecisionPath path, [InstantHandle] Action<JobDecisionPathBuilder> configure)
    {
        _EnsureOpen();
        Argument.IsNotNull(path);
        Argument.IsNotNull(configure);
        var validated = JobContract.ValidateName(path.Name);

        if (!_declaredNames.Add(validated))
        {
            throw new InvalidOperationException(
                $"Duplicate decision path '{validated}'; each path name may be declared once per decider."
            );
        }

        var pathBuilder = new JobDecisionPathBuilder(_owner, validated);
        try
        {
            configure(pathBuilder);
        }
        finally
        {
            pathBuilder.Close();
        }

        _EnsureOpen();

        if (pathBuilder.Root is null)
        {
            throw new InvalidOperationException(
                $"Decision path '{validated}' has no root step; call Then(...) inside Path(...) or use Path(path) to declare an empty path."
            );
        }

        _entries.Add((path, pathBuilder.Root));
        return this;
    }

    private void _EnsureOpen()
    {
        if (_closed)
        {
            throw new InvalidOperationException("Cannot declare decision paths after Decide(...) has completed.");
        }

        _owner.EnsureNotBuilt();
    }
}
