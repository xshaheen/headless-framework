// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Serializer;
using AccountId = Headless.Primitives.AccountId;
using MoneyAmount = Headless.Primitives.MoneyAmount;
using Month = Headless.Primitives.Month;
using UserId = Headless.Primitives.UserId;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Extension methods for registering Headless building-block primitive type converter mappings on a
/// <see cref="ModelConfigurationBuilder"/>.
/// </summary>
public static class HeadlessModelConfigurationBuilderExtensions
{
    /// <summary>
    /// Registers default column precision rules and value converters for the Headless primitive types
    /// (<c>MoneyAmount</c>, <c>Month</c>, <c>UserId</c>, <c>AccountId</c>, <c>LocalizedText</c>,
    /// <c>ExtraProperties</c>, <c>StoredFile</c>, <c>StoredImage</c>) and configures <see cref="decimal"/> precision
    /// and <see cref="Enum"/> string storage globally.
    /// </summary>
    /// <param name="b">The model configuration builder from <c>ConfigureConventions</c>.</param>
    /// <param name="enumNaming">
    /// The host's enum naming, which a <c>HeadlessDbContext</c> finds by itself and a plain <see cref="DbContext"/> passes
    /// here. Its <see cref="EnumNaming.Storage"/> decides whether enum columns follow the naming; the JSON the framework's
    /// converters write always does. EF Core builds one model per context type, so every instance of the context has to
    /// pass the same naming.
    /// </param>
    public static void AddBuildingBlocksPrimitivesConvertersMappings(
        this ModelConfigurationBuilder b,
        EnumNaming? enumNaming = null
    )
    {
        b.Properties<decimal?>().HavePrecision(32, 10);
        b.Properties<decimal>().HavePrecision(32, 10);
        var enums = b.Properties<Enum>().HaveMaxLength(DomainConstants.EnumMaxLength);

        // A conversion set here counts as the application's own, which would hide a column that sets one itself, so the
        // convention below converts the columns left without one.
        if (enumNaming?.Storage != EnumStorageNaming.SamePolicy)
        {
            enums.HaveConversion<string>();
        }

        if (enumNaming is not null)
        {
            b.Conventions.Add(_ => new HeadlessEnumNamingModelConvention(enumNaming));
        }

        b.Properties<Month>().HaveConversion<MonthValueConverter>();
        b.Properties<MoneyAmount>().HaveConversion<MoneyAmountValueConverter>().HavePrecision(32, 10);
        b.Properties<UserId>().HaveConversion<UserIdValueConverter>();
        b.Properties<AccountId>().HaveConversion<AccountIdValueConverter>();
        // StoredFile and StoredImage carry mutable members (Container, Metadata), so they need a deep comparer for an
        // in-place change to be saved. A structural one avoids serializing the value on every change-detection pass.
        b.Properties<StoredFile>().HaveConversion<JsonValueConverter<StoredFile>, FileValueComparer>();
        b.Properties<StoredImage>().HaveConversion<JsonValueConverter<StoredImage>, ImageValueComparer>();
        b.Properties<LocalizedText>().HaveConversion<LocalizedTextValueConverter, LocalizedTextValueComparer>();
        b.Properties<ExtraProperties>().HaveConversion<ExtraPropertiesValueConverter, ExtraPropertiesValueComparer>();
    }

    /// <summary>
    /// Registers the <see cref="LocalizedText"/> value converter, value comparer, and provider-aware model
    /// finalization convention (<see cref="HeadlessLocalizedTextModelConvention"/>) for a plain
    /// <see cref="DbContext"/> that does not inherit from <c>HeadlessDbContext</c>.
    /// </summary>
    /// <param name="configurationBuilder">The model configuration builder from <c>ConfigureConventions</c>.</param>
    /// <param name="providerName">
    /// The EF Core provider name (<c>Database.ProviderName</c>), such as <c>"Npgsql.EntityFrameworkCore.PostgreSQL"</c>,
    /// <c>"Microsoft.EntityFrameworkCore.SqlServer"</c>, or <c>"Microsoft.EntityFrameworkCore.Sqlite"</c>.
    /// </param>
    /// <returns>The configuration builder, for chaining.</returns>
    [PublicAPI]
    public static ModelConfigurationBuilder AddHeadlessLocalizedText(
        this ModelConfigurationBuilder configurationBuilder,
        string? providerName
    )
    {
        Argument.IsNotNull(configurationBuilder);

        configurationBuilder
            .Properties<LocalizedText>()
            .HaveConversion<LocalizedTextValueConverter, LocalizedTextValueComparer>();
        configurationBuilder.Conventions.Add(_ => new HeadlessLocalizedTextModelConvention(providerName));

        return configurationBuilder;
    }
}
