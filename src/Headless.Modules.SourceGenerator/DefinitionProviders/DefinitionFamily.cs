// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator.DefinitionProviders;

/// <summary>What a definition provider defines. The name is a part of the names in the family's packages.</summary>
internal enum DefinitionFamily
{
    Permission = 0,
    Setting = 1,
    Feature = 2,
}

internal static class DefinitionFamilyExtensions
{
    extension(DefinitionFamily family)
    {
        /// <summary>The namespace of the family, which is also the assembly of the package that sets it up.</summary>
        public string Namespace => $"Headless.{family}s";

        /// <summary>The kind of the fact that states a key of the family.</summary>
        public string FactKind =>
            family switch
            {
                DefinitionFamily.Permission => "permission",
                DefinitionFamily.Setting => "setting",
                _ => "feature",
            };
    }
}
