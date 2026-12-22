// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Serializer;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.EntityFramework;

/// <summary>
/// Carries the host's <see cref="EnumNaming"/> on the context options, where the model builder finds it.
/// </summary>
/// <remarks>
/// EF Core caches a model per context type inside its internal service provider. The naming is part of that provider's
/// key, so two hosts in one process with different namings each build their own model.
/// </remarks>
internal sealed class EnumNamingDbContextOptionsExtension(EnumNaming naming) : IDbContextOptionsExtension
{
    public EnumNaming Naming { get; } = naming;

    public DbContextOptionsExtensionInfo Info => field ??= new ExtensionInfo(this);

    // The naming adds no EF Core service; it only separates internal providers through the hash below.
    public void ApplyServices(IServiceCollection services) { }

    public void Validate(IDbContextOptions options) { }

    private sealed class ExtensionInfo(EnumNamingDbContextOptionsExtension extension)
        : DbContextOptionsExtensionInfo(extension)
    {
        private readonly EnumNaming _naming = extension.Naming;

        public override bool IsDatabaseProvider => false;

        public override string LogFragment => $"EnumStorageNaming={_naming.Storage} ";

        public override int GetServiceProviderHashCode() =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(_naming.Policy), _naming.Storage);

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) =>
            other is ExtensionInfo info
            && ReferenceEquals(info._naming.Policy, _naming.Policy)
            && info._naming.Storage == _naming.Storage;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            debugInfo["Headless:EnumStorageNaming"] = _naming.Storage.ToString();
        }
    }
}
