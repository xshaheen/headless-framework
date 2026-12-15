// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Api;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Names the document after the application assembly's product (<c>My.Product</c> becomes <c>My Product API</c>) and
/// describes the framework's response conventions.
/// </summary>
/// <remarks>
/// The native default title is <c>{ApplicationName} | {documentName}</c>. Surface documents and transformers added
/// after the Headless ones override the title.
/// </remarks>
internal sealed class DocumentInfoTransformer : IOpenApiDocumentTransformer
{
    public Task TransformAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        document.Info ??= new OpenApiInfo();

        // A test runner owns the process entry point even when the host serves another application's document.
        var application = WireContractAssemblyDiscovery.ResolveRootAssembly(context.ApplicationServices);
        if (application?.GetAssemblyProduct()?.Replace('.', ' ') is { Length: > 0 } productName)
        {
            document.Info.Title = productName.EnsureEndsWith(" API");
        }

        document.Info.Description ??= SwaggerInformation.ResponsesDescription;

        return Task.CompletedTask;
    }
}
