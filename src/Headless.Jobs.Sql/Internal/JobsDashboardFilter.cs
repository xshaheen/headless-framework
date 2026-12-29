// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Jobs.Internal;

/// <summary>
/// The conditions of one read and the parameters they name. It numbers the parameters itself, so conditions composed
/// from several places never collide, and one filter can bind several commands.
/// </summary>
internal sealed class JobsDashboardFilter
{
    private readonly List<string> _conditions = [];
    private readonly List<Action<JobsCommand>> _bindings = [];
    private int _parameterCount;

    public string Clause => _conditions.Count == 0 ? "" : "WHERE " + string.Join(" AND ", _conditions);

    public JobsDashboardFilter Where(string condition)
    {
        _conditions.Add(condition);

        return this;
    }

    /// <summary>Reserves a parameter and returns its bare name, the form the dialect's fragments take.</summary>
    /// <param name="bind">Binds the value under the reserved name.</param>
    public string Name(Action<JobsCommand, string> bind)
    {
        var name = string.Create(CultureInfo.InvariantCulture, $"dash{_parameterCount++}");
        _bindings.Add(command => bind(command, name));

        return name;
    }

    /// <summary>Reserves a parameter and returns its placeholder.</summary>
    /// <param name="bind">Binds the value under the reserved name.</param>
    public string Parameter(Action<JobsCommand, string> bind)
    {
        return "@" + Name(bind);
    }

    public JobsCommand Bind(JobsCommand command)
    {
        foreach (var binding in _bindings)
        {
            binding(command);
        }

        return command;
    }
}
