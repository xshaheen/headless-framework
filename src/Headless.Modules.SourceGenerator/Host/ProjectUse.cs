// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>One place where the project adds a module, sends a request, registers a request handler, or passes on a topic.</summary>
/// <param name="Kind">One of <see cref="HostFactKinds"/>.</param>
/// <param name="TypeName">
/// The fully qualified type the place names, or <see langword="null"/> when it does not exist before this generator ran.
/// </param>
/// <param name="IsOwnModule">
/// Whether the place names the module of the project itself, when the project has one. The compiler that runs this
/// generator cannot see that module yet, and may see the module of another project behind the same name.
/// </param>
internal sealed record ProjectUse(string Kind, string? TypeName, bool IsOwnModule = false);
