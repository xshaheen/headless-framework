// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;

namespace Headless.Modules.Generator.Host;

/// <summary>An exemption and where it is. Only the report of an exemption reads the location.</summary>
internal sealed record LocatedExemption(HostExemption Exemption, LocationInfo? Location);
