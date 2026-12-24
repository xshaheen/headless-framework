// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema.Generator;

return ProgramRunner.Run(args, Console.Error);

namespace Headless.ConfigurationSchema.Generator
{
    internal static class ProgramRunner
    {
        public static int Run(string[] args, TextWriter errorWriter)
        {
            if (!_TryParseArguments(args, out var parsed, out var parseError))
            {
                errorWriter.WriteLine(parseError);
                return 2;
            }

            try
            {
                ConfigurationSchemaGenerator.GenerateFile(
                    parsed.InputAssemblyPath,
                    parsed.ReferencePaths,
                    parsed.RuntimeReferencePaths,
                    parsed.OutputPath
                );

                return 0;
            }
            catch (Exception ex)
            {
                errorWriter.WriteLine($"Failed to generate configuration schema: {ex}");
                return 1;
            }
        }

        private static bool _TryParseArguments(string[] rawArgs, out ParsedArguments parsed, out string error)
        {
            var expandedArgs = _ExpandResponseFiles(rawArgs, out var expandError);
            if (expandError is not null)
            {
                parsed = default;
                error = expandError;
                return false;
            }

            string? input = null;
            string? output = null;
            var references = new List<string>();
            var runtimeReferences = new List<string>();

            for (var i = 0; i < expandedArgs.Count; i++)
            {
                var token = expandedArgs[i];

                switch (token)
                {
                    case "--input":
                        if (!_TryReadNextValue(expandedArgs, ref i, "--input", out input, out error))
                        {
                            parsed = default;
                            return false;
                        }

                        break;

                    case "--output":
                        if (!_TryReadNextValue(expandedArgs, ref i, "--output", out output, out error))
                        {
                            parsed = default;
                            return false;
                        }

                        break;

                    case "--reference":
                        if (!_TryReadNextValue(expandedArgs, ref i, "--reference", out var reference, out error))
                        {
                            parsed = default;
                            return false;
                        }

                        references.Add(reference);
                        break;

                    case "--runtime-reference":
                        if (
                            !_TryReadNextValue(
                                expandedArgs,
                                ref i,
                                "--runtime-reference",
                                out var runtimeReference,
                                out error
                            )
                        )
                        {
                            parsed = default;
                            return false;
                        }

                        runtimeReferences.Add(runtimeReference);
                        break;

                    default:
                        parsed = default;
                        error = $"Unknown argument '{token}'.";
                        return false;
                }
            }

            if (string.IsNullOrWhiteSpace(input))
            {
                parsed = default;
                error = "Missing required argument '--input'.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(output))
            {
                parsed = default;
                error = "Missing required argument '--output'.";
                return false;
            }

            parsed = new ParsedArguments(input, references, runtimeReferences, output);
            error = string.Empty;
            return true;
        }

        private static List<string> _ExpandResponseFiles(string[] rawArgs, out string? error)
        {
            var result = new List<string>(rawArgs.Length);

            foreach (var arg in rawArgs)
            {
                if (arg.Length > 1 && arg[0] == '@')
                {
                    var rspPath = arg[1..];
                    if (!File.Exists(rspPath))
                    {
                        error = $"Response file not found: '{rspPath}'.";
                        return result;
                    }

                    foreach (var line in File.ReadLines(rspPath))
                    {
                        var trimmed = line.Trim();
                        if (trimmed.Length == 0 || trimmed[0] == '#')
                        {
                            continue;
                        }

                        _SplitResponseLine(trimmed, result);
                    }
                }
                else
                {
                    result.Add(arg);
                }
            }

            error = null;
            return result;
        }

        private static void _SplitResponseLine(string line, List<string> tokens)
        {
            var current = new StringBuilder();
            var inQuotes = false;

            for (var i = 0; i < line.Length; i++)
            {
                var ch = line[i];

                if (ch == '"')
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }

                    continue;
                }

                if (!inQuotes && char.IsWhiteSpace(ch))
                {
                    if (current.Length > 0)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                    }

                    continue;
                }

                current.Append(ch);
            }

            if (current.Length > 0)
            {
                tokens.Add(current.ToString());
            }
        }

        private static bool _TryReadNextValue(
            List<string> args,
            ref int index,
            string optionName,
            out string value,
            out string error
        )
        {
            if (index + 1 >= args.Count)
            {
                value = string.Empty;
                error = $"Missing value for '{optionName}'.";
                return false;
            }

            index++;
            value = args[index];
            error = string.Empty;
            return true;
        }

        private readonly record struct ParsedArguments(
            string InputAssemblyPath,
            List<string> ReferencePaths,
            List<string> RuntimeReferencePaths,
            string OutputPath
        );
    }
}
