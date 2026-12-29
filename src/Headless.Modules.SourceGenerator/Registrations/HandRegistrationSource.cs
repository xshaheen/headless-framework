// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator.Registrations;

/// <summary>Who creates the objects of a class that is registered by hand.</summary>
internal enum HandRegistrationSource
{
    /// <summary>A method that is not one of the container's own, such as <c>AddDbContext</c>. Nobody can tell.</summary>
    Unknown = 0,

    /// <summary>The container, from the class's constructor.</summary>
    Container = 1,

    /// <summary>The registration itself, through a factory or an object.</summary>
    Code = 2,
}
