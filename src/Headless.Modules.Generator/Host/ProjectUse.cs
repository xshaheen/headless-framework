// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.Generator.Host;

/// <summary>One place where the project adds a module, sends a request, registers a request handler, or passes on a topic.</summary>
/// <param name="Kind">One of <see cref="HostFactKinds"/>.</param>
/// <param name="TypeName">The fully qualified type the place names.</param>
internal sealed record ProjectUse(string Kind, string TypeName);
