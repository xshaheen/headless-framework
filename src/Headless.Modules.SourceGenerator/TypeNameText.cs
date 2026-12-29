// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator;

/// <summary>Reads the names that <see cref="RoleTypeNames"/> writes.</summary>
internal static class TypeNameText
{
    /// <summary>The name as a message shows it.</summary>
    public static string Display(string typeName) => typeName.Replace("global::", "");

    /// <summary>
    /// The first type argument of <paramref name="typeName"/>, such as the request of <c>IRequestHandler&lt;,&gt;</c>, or
    /// <see langword="null"/> when it has none.
    /// </summary>
    public static string? FirstArgumentOf(string? typeName)
    {
        var start = typeName?.IndexOf('<') ?? -1;

        if (start < 0)
        {
            return null;
        }

        var depth = 0;

        for (var index = start + 1; index < typeName!.Length; index++)
        {
            switch (typeName[index])
            {
                // An array of two dimensions has a comma of its own.
                case '<' or '[':
                    depth++;
                    break;
                case '>' or ',' when depth == 0:
                    return typeName.Substring(start + 1, index - start - 1);
                case '>' or ']':
                    depth--;
                    break;
            }
        }

        return null;
    }
}
