// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.AppMap.Generator;

/// <summary>
/// Writes the map of a host beside its build output, and compares it with the committed file or rewrites that file. What
/// it prints is the text of the build error.
/// </summary>
internal static class AppMapTool
{
    private const int _Success = 0;
    private const int _Failure = 1;
    private const int _Difference = 2;

    // A renamed project changes every line of it. The file in obj/ has the rest.
    private const int _ShownChanges = 20;

    /// <param name="argumentsFile">The file <see cref="AppMapOptions"/> reads.</param>
    /// <param name="isUpdate">Whether to write the committed file instead of comparing with it.</param>
    /// <param name="output">Where to say what is wrong.</param>
    /// <returns>The exit code. Every code but 0 fails the build with what is in <paramref name="output"/>.</returns>
    public static int Run(string argumentsFile, bool isUpdate, TextWriter output)
    {
        try
        {
            return _Run(AppMapOptions.Read(argumentsFile), isUpdate, output);
        }
#pragma warning disable CA1031 // The process ends here, and the build shows what went wrong in its own error.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // The stack helps only with a defect of this tool.
            var reason = exception is IOException or UnauthorizedAccessException or InvalidDataException
                ? exception.Message
                : exception.ToString();
            output.WriteLine($"The app map failed: {reason}");

            return _Failure;
        }
    }

    private static int _Run(AppMapOptions options, bool isUpdate, TextWriter output)
    {
        var projects = _ReadProjects(options);
        var name = Path.GetFileName(options.Map);
        var committed = MapFile.Read(options.Map);

        if (!options.IsApplication || !IsHost(projects))
        {
            // An update of a whole solution reaches executables that are no hosts.
            if (committed is null)
            {
                return _Success;
            }

            output.WriteLine(
                $"{name} is here, and {Path.GetFileName(options.Project)} is no host, so nothing keeps the file up to date. A host is an executable, but no test project, that calls AddModule or references a project that adds the modules. Delete the file."
            );

            return _Difference;
        }

        var current = AppMapText.Write(projects);
        MapFile.Write(options.Output, current);

        if (string.Equals(committed, current, StringComparison.Ordinal))
        {
            return _Success;
        }

        if (isUpdate)
        {
            MapFile.Write(options.Map, current);

            return _Success;
        }

        _Explain(options, name, AppMapText.Compare(committed ?? "", current), output);

        return _Difference;
    }

    // The host comes first, as in its own build, and each assembly counts once on however many paths it is reached.
    private static List<DeclaringProject> _ReadProjects(AppMapOptions options) =>
        [
            FactReader.Read(options.Assembly) ?? new DeclaringProject("", Module: null, []),
            .. options
                .References.Select(FactReader.Read)
                .OfType<DeclaringProject>()
                .DistinctBy(project => project.Name, StringComparer.Ordinal),
        ];

    /// <summary>Whether the first of <paramref name="projects"/> puts modules together, by the rule of the host checks.</summary>
    /// <remarks>A framework package adds its own module inside its setup, which makes no executable a host.</remarks>
    internal static bool IsHost(IReadOnlyList<DeclaringProject> projects) =>
        projects[0].AddsModule || projects.Skip(1).Any(project => project.AddsOtherModule);

    private static void _Explain(AppMapOptions options, string name, IReadOnlyList<string> changes, TextWriter output)
    {
        var framework = options.Framework.Length == 0 ? "" : $" for {options.Framework}";

        output.WriteLine(
            $"{name} is not what {Path.GetFileName(options.Project)} and the projects it references declare{framework}."
        );

        foreach (var change in changes.Take(_ShownChanges))
        {
            output.WriteLine(change);
        }

        if (changes.Count > _ShownChanges)
        {
            output.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"and {changes.Count - _ShownChanges} more. The whole map is in {options.Output}"
                )
            );
        }

        if (changes.Count == 0)
        {
            output.WriteLine("Only the order, the spacing, or a comment differs.");
        }

        var configuration = options.Configuration is "" or "Debug" ? "" : $" -c {options.Configuration}";

        output.WriteLine(
            $"If you meant this change, run 'dotnet build \"{options.Project}\"{configuration} -p:UpdateAppMap=true' and commit {name}."
        );

        // The frameworks share one file, so an update cannot fix a difference between them.
        if (options.Framework.Length > 0)
        {
            output.WriteLine(
                $"If {options.Framework} declares something else than the other frameworks on purpose, set HeadlessAppMapPath in the project file to give it a file of its own."
            );
        }
    }
}
