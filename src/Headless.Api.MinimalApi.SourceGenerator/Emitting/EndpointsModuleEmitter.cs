// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Api.MinimalApi.SourceGenerator.Emitting;

/// <summary>Writes the per-assembly module source from an <see cref="EndpointsModuleModel"/>.</summary>
/// <remarks>
/// Every type is written fully qualified, so the generated file never depends on a <see langword="using"/> and cannot be
/// captured by a namespace that shares a segment with the assembly name.
/// </remarks>
internal static class EndpointsModuleEmitter
{
    private const string _EndpointGroup = "global::Headless.Api.IEndpointGroup";
    private const string _EndpointRouteBuilder = "global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder";
    private const string _MapEndpoints = "global::Headless.Api.RouteBuilderExtensions.MapEndpoints";

    public static string Emit(EndpointsModuleModel model)
    {
        var writer = new SourceCodeBuilder();

        writer.AppendSourceHeader("Headless.Api.MinimalApi.SourceGenerator");

        // [Obsolete] warns whoever maps the group by hand, and an application cannot suppress a warning in this file.
        writer.AppendLine("#pragma warning disable CS0612, CS0618");
        writer.NewLine();
        writer.AppendLine($"namespace {NamespaceName.From(model.AssemblyName)}");
        writer.OpenBracket();
        writer.AppendLine(
            "/// <summary>Every endpoint group of this assembly. Map it with <c>app.MapEndpoints&lt;EndpointsModule&gt;()</c>.</summary>"
        );
        writer.AppendLine($"public sealed class {SourceGeneratorConstants.ModuleClassName} : {_EndpointGroup}");
        writer.OpenBracket();
        writer.AppendLine($"private {SourceGeneratorConstants.ModuleClassName}() {{ }}");
        writer.NewLine();
        writer.AppendLine($"static void {_EndpointGroup}.Map({_EndpointRouteBuilder} endpoints)");
        writer.OpenBracket();

        // A constrained generic call reaches a group that implements Map explicitly, which TypeName.Map(...) cannot.
        foreach (var typeName in model.GroupTypeNames)
        {
            writer.AppendLine($"{_MapEndpoints}<{typeName}>(endpoints);");
        }

        writer.CloseBracket();
        writer.CloseBracket();
        writer.CloseBracket();

        return writer.ToString();
    }
}
