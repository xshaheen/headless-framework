// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Hosting;

/// <summary>
/// Marks a module as added to one service collection. The container lists the markers in the order the modules were
/// added.
/// </summary>
/// <param name="Module">The generated module class, which lives in the assembly of the project it registers.</param>
internal sealed record AddedModule(Type Module);
