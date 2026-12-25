// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Serializer;

/// <summary>Registers the host's enum naming.</summary>
[PublicAPI]
public static class SetupEnumNaming
{
    /// <summary>
    /// Gives the host one spelling for its enum values, read by HTTP JSON, route, query, header, and form binding, the
    /// OpenAPI document, the application JSON the framework stores and sends (messages, job requests, cache entries,
    /// blobs, settings, JSON columns), and, when <paramref name="storage"/> says so, EF Core columns. Without this call
    /// every layer keeps its own default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The order relative to other registrations does not matter. Registers the <see cref="EnumNaming"/> as a singleton,
    /// so application code can inject it.
    /// </para>
    /// <para>
    /// On a live host this changes the spelling of new messages, cache entries, and JSON rows. This host still reads the
    /// ones written before, but an instance or service without the naming cannot read the new ones, and a database query
    /// that compares the text inside a JSON column misses the old ones until they are rewritten.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="policy">The policy, such as <see cref="JsonNamingPolicy.SnakeCaseLower"/>.</param>
    /// <param name="storage">
    /// How EF Core stores the application's enum columns: <see cref="EnumStorageNaming.SamePolicy"/> for a new database,
    /// <see cref="EnumStorageNaming.MemberName"/> for one whose rows keep the C# member names.
    /// </param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/> or <paramref name="policy"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="storage"/> is not a declared value.</exception>
    /// <exception cref="InvalidOperationException">The host already has a different enum naming.</exception>
    public static IServiceCollection AddHeadlessEnumNaming(
        this IServiceCollection services,
        JsonNamingPolicy policy,
        EnumStorageNaming storage
    )
    {
        Argument.IsNotNull(services);

        var naming = new EnumNaming(policy, storage);
        var existing = services.FirstOrDefault(x => !x.IsKeyedService && x.ServiceType == typeof(EnumNaming));

        if (existing is null)
        {
            return services.AddSingleton(naming);
        }

        if (
            existing.ImplementationInstance is EnumNaming registered
            && ReferenceEquals(registered.Policy, naming.Policy)
            && registered.Storage == naming.Storage
        )
        {
            return services;
        }

        throw new InvalidOperationException(
            "The host already has a different enum naming. Call AddHeadlessEnumNaming once, with one policy and one "
                + "storage choice, because every layer has to spell an enum the same way."
        );
    }
}
