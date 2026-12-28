// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>An exemption and where it is. Only the report of an exemption reads the location.</summary>
internal sealed record LocatedExemption(HostExemption Exemption, LocationInfo? Location);
