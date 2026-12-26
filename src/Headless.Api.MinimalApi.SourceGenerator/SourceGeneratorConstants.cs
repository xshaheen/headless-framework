// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api.MinimalApi.SourceGenerator;

/// <summary>Type names and file names the endpoint source generator depends on.</summary>
internal static class SourceGeneratorConstants
{
    public const string EndpointGroupInterfaceName = "IEndpointGroup";
    public const string EndpointGroupNamespace = "Headless.Api";
    public const string ModuleClassName = "EndpointsModule";
    public const string GeneratedFileName = "EndpointsModule.g.cs";
    public const string MapExtensionsTypeName = "Microsoft.AspNetCore.Builder.EndpointRouteBuilderExtensions";

    // The MapFallback overloads that take a RequestDelegate live in a class of their own.
    public const string FallbackMapExtensionsTypeName =
        "Microsoft.AspNetCore.Builder.FallbackEndpointRouteBuilderExtensions";

    public const string ResultTypeName = "Headless.Primitives.Result";
    public const string ResultOfTTypeName = "Headless.Primitives.Result`1";
}
