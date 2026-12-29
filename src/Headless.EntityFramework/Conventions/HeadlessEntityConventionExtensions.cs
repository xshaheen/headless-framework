// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Primitives;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.EntityFrameworkCore;

public static class HeadlessEntityConventionExtensions
{
    /// <summary>
    /// Configures all headless conventions for the given entity type builder.
    /// Applies concurrency stamp, extra properties, delete audit, create audit,
    /// and update audit configurations.
    /// </summary>
    public static void ConfigureHeadlessConvention(this EntityTypeBuilder builder)
    {
        builder.TryConfigureConcurrencyStamp();
        builder.TryConfigureExtraProperties();
        builder.TryConfigureDeleteAudit();
        builder.TryConfigureCreateAudit();
        builder.TryConfigureUpdateAudit();
    }

    #region Configure ICreateAudit

    /// <summary>
    /// Configures a required <c>CreatedById</c> foreign key and <c>CreatedBy</c> navigation for entities
    /// that implement <c>ICreateAudit&lt;TId, TCreator&gt;</c> with a non-nullable actor reference.
    /// </summary>
    public static void ConfigureRequiredCreateAudit<TId, TEntity, TCreator>(this EntityTypeBuilder<TEntity> builder)
        where TEntity : class, ICreateAudit<TId, TCreator>
        where TCreator : class
    {
        builder.Property(x => x.CreatedById).IsRequired();

        builder
            .HasOne(x => x.CreatedBy)
            .WithMany()
            .HasForeignKey(x => x.CreatedById)
            .IsRequired()
            .OnDelete(DeleteBehavior.Restrict);
    }

    /// <summary>
    /// Configures an optional <c>CreatedById</c> foreign key and <c>CreatedBy</c> navigation for entities
    /// that implement <c>ICreateAudit&lt;TId?, TCreator?&gt;</c> with a nullable actor reference.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TId"/> is a value type that cannot hold <see langword="null"/>, such as <c>Guid</c>.
    /// </exception>
    public static void ConfigureOptionalCreateAudit<TId, TEntity, TCreator>(this EntityTypeBuilder<TEntity> builder)
        where TEntity : class, ICreateAudit<TId?, TCreator?>
        where TCreator : class
    {
        builder.Property(x => x.CreatedById).IsRequired(false);

        builder
            .HasOne(x => x.CreatedBy)
            .WithMany()
            .HasForeignKey(x => x.CreatedById)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);
    }

    /// <summary>
    /// Applies create-audit column configuration if the entity type implements <c>ICreateAudit</c>.
    /// No-ops silently when the entity does not implement the interface.
    /// </summary>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="isRequired">Whether <c>CreatedById</c> is required. Defaults to <see langword="false"/>.</param>
    public static void TryConfigureCreateAudit(this EntityTypeBuilder builder, bool isRequired = false)
    {
        if (!builder.Metadata.ClrType.IsAssignableTo<ICreateAudit>())
        {
            return;
        }

        const string createdAtName = nameof(ICreateAudit.CreatedAt);
        const string createdByIdName = nameof(ICreateAudit<>.CreatedById);
        const string createdByName = nameof(ICreateAudit<,>.CreatedBy);

        builder.Property(createdAtName).IsRequired().HasColumnName(createdAtName);

        if (
            builder
                .Metadata.ClrType.GetInterfaces()
                .Any(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(ICreateAudit<,>))
        )
        {
            builder
                .Property(createdByIdName)
                .IsRequired(isRequired)
                .HasColumnName(createdByIdName)
                .HasMaxLength(DomainConstants.IdMaxLength);

            builder
                .HasOne(createdByName)
                .WithMany()
                .HasForeignKey(createdByIdName)
                .IsRequired(isRequired)
                .OnDelete(DeleteBehavior.Restrict);
        }
        else if (
            builder
                .Metadata.ClrType.GetInterfaces()
                .Any(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(ICreateAudit<>))
        )
        {
            builder
                .Property(createdByIdName)
                .IsRequired(isRequired)
                .HasColumnName(createdByIdName)
                .HasMaxLength(DomainConstants.IdMaxLength);
        }
    }

    /// <summary>Applies create-audit column configuration for a strongly-typed entity builder.</summary>
    public static void ConfigureCreateAudit<TEntity>(this EntityTypeBuilder<TEntity> b)
        where TEntity : class, ICreateAudit
    {
        b.TryConfigureCreateAudit();
    }

    #endregion

    #region Configure IUpdateAudit

    /// <summary>
    /// Applies update-audit column configuration if the entity type implements <c>IUpdateAudit</c>.
    /// No-ops silently when the entity does not implement the interface.
    /// </summary>
    public static void TryConfigureUpdateAudit(this EntityTypeBuilder builder)
    {
        if (!builder.Metadata.ClrType.IsAssignableTo<IUpdateAudit>())
        {
            return;
        }

        const string updatedAtName = nameof(IUpdateAudit.UpdatedAt);
        const string updatedByIdName = nameof(IUpdateAudit<>.UpdatedById);
        const string updatedByName = nameof(IUpdateAudit<,>.UpdatedBy);

        builder.Property(updatedAtName).IsRequired(false).HasColumnName(updatedAtName);

        if (
            builder
                .Metadata.ClrType.GetInterfaces()
                .Any(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IUpdateAudit<,>))
        )
        {
            builder
                .Property(updatedByIdName)
                .IsRequired(false)
                .HasColumnName(updatedByIdName)
                .HasMaxLength(DomainConstants.IdMaxLength);

            builder
                .HasOne(updatedByName)
                .WithMany()
                .HasForeignKey(updatedByIdName)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);
        }
        else if (
            builder
                .Metadata.ClrType.GetInterfaces()
                .Any(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IUpdateAudit<>))
        )
        {
            builder
                .Property(updatedByIdName)
                .IsRequired(false)
                .HasColumnName(updatedByIdName)
                .HasMaxLength(DomainConstants.IdMaxLength);
        }
    }

    /// <summary>Applies update-audit column configuration for a strongly-typed entity builder.</summary>
    public static void ConfigureUpdateAudit<TEntity>(this EntityTypeBuilder<TEntity> b)
        where TEntity : class, IUpdateAudit
    {
        b.TryConfigureUpdateAudit();
    }

    /// <summary>
    /// Configures <c>UpdatedById</c> and <c>UpdatedAt</c> as optional, and wires the <c>UpdatedBy</c>
    /// navigation with a restrict delete behavior.
    /// </summary>
    /// <remarks>
    /// An entity has no updater until its first update, so <typeparamref name="TId"/> must be able to hold
    /// <see langword="null"/>: a nullable value type such as <c>Guid?</c>, or a reference type.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TId"/> is a value type that cannot hold <see langword="null"/>, such as <c>Guid</c>.
    /// </exception>
    public static void ConfigureUpdateAudit<TId, TEntity, TCreator>(this EntityTypeBuilder<TEntity> builder)
        where TEntity : class, IUpdateAudit<TId, TCreator>
        where TCreator : class
    {
        builder.Property(x => x.UpdatedById).IsRequired(false);
        builder.Property(x => x.UpdatedAt).IsRequired(false);

        builder
            .HasOne(x => x.UpdatedBy)
            .WithMany()
            .HasForeignKey(x => x.UpdatedById)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);
    }

    #endregion

    #region Configure IDeletedAudit

    /// <summary>
    /// Applies delete-audit column configuration if the entity type implements <c>IDeleteAudit</c>.
    /// No-ops silently when the entity does not implement the interface.
    /// </summary>
    public static void TryConfigureDeleteAudit(this EntityTypeBuilder builder)
    {
        if (!builder.Metadata.ClrType.IsAssignableTo<IDeleteAudit>())
        {
            return;
        }

        const string isDeletedName = nameof(IDeleteAudit.IsDeleted);
        const string deletedAtName = nameof(IDeleteAudit.DeletedAt);
        const string restoredAtName = nameof(IDeleteAudit.RestoredAt);
        const string deletedByIdName = nameof(IDeleteAudit<>.DeletedById);
        const string restoredByIdName = nameof(IDeleteAudit<>.RestoredById);
        const string deletedByName = nameof(IDeleteAudit<,>.DeletedBy);
        const string restoredByName = nameof(IDeleteAudit<,>.RestoredBy);

        builder.Property(isDeletedName).IsRequired().HasDefaultValue(value: false).HasColumnName(isDeletedName);
        builder.Property(deletedAtName).IsRequired(false).HasColumnName(deletedAtName);
        builder.Property(restoredAtName).IsRequired(false).HasColumnName(restoredAtName);

        if (
            builder
                .Metadata.ClrType.GetInterfaces()
                .Any(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IDeleteAudit<,>))
        )
        {
            builder
                .Property(deletedByIdName)
                .IsRequired(false)
                .HasColumnName(deletedByIdName)
                .HasMaxLength(DomainConstants.IdMaxLength);

            builder
                .Property(restoredByIdName)
                .IsRequired(false)
                .HasColumnName(restoredByIdName)
                .HasMaxLength(DomainConstants.IdMaxLength);

            builder
                .HasOne(deletedByName)
                .WithMany()
                .HasForeignKey(deletedByIdName)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);

            builder
                .HasOne(restoredByName)
                .WithMany()
                .HasForeignKey(restoredByIdName)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);
        }
        else if (
            builder
                .Metadata.ClrType.GetInterfaces()
                .Any(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IDeleteAudit<>))
        )
        {
            builder
                .Property(deletedByIdName)
                .IsRequired(false)
                .HasColumnName(deletedByIdName)
                .HasMaxLength(DomainConstants.IdMaxLength);

            builder
                .Property(restoredByIdName)
                .IsRequired(false)
                .HasColumnName(restoredByIdName)
                .HasMaxLength(DomainConstants.IdMaxLength);
        }
    }

    /// <summary>Applies delete-audit column configuration for a strongly-typed entity builder.</summary>
    public static void ConfigureDeleteAudit<TEntity>(this EntityTypeBuilder<TEntity> b)
        where TEntity : class, IDeleteAudit
    {
        b.TryConfigureDeleteAudit();
    }

    /// <summary>
    /// Configures <c>IsDeleted</c> as required with a default of <see langword="false"/> and the delete and restore
    /// columns as optional, and wires the <c>DeletedBy</c> and <c>RestoredBy</c> navigations with a restrict delete
    /// behavior.
    /// </summary>
    /// <remarks>
    /// An entity has no deleter until its first soft delete, so <typeparamref name="TId"/> must be able to hold
    /// <see langword="null"/>: a nullable value type such as <c>Guid?</c>, or a reference type.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TId"/> is a value type that cannot hold <see langword="null"/>, such as <c>Guid</c>.
    /// </exception>
    public static void ConfigureDeleteAudit<TId, TEntity, TCreator>(this EntityTypeBuilder<TEntity> builder)
        where TEntity : class, IDeleteAudit<TId, TCreator>
        where TCreator : class
    {
        builder.Property(x => x.IsDeleted).IsRequired().HasDefaultValue(value: false);
        builder.Property(x => x.DeletedById).IsRequired(false);
        builder.Property(x => x.DeletedAt).IsRequired(false);
        builder.Property(x => x.RestoredById).IsRequired(false);
        builder.Property(x => x.RestoredAt).IsRequired(false);

        builder
            .HasOne(x => x.DeletedBy)
            .WithMany()
            .HasForeignKey(x => x.DeletedById)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);

        builder
            .HasOne(x => x.RestoredBy)
            .WithMany()
            .HasForeignKey(x => x.RestoredById)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);
    }

    #endregion

    #region Configure IHasConcurrencyStamp

    /// <summary>
    /// Configures the <c>ConcurrencyStamp</c> column as an optimistic-concurrency token if the entity
    /// implements <c>IHasConcurrencyStamp</c>. No-ops silently otherwise.
    /// </summary>
    public static void TryConfigureConcurrencyStamp(this EntityTypeBuilder b)
    {
        if (b.Metadata.ClrType.IsAssignableTo<IHasConcurrencyStamp>())
        {
            b.Property(nameof(IHasConcurrencyStamp.ConcurrencyStamp))
                .IsConcurrencyToken()
                .HasMaxLength(DomainConstants.ConcurrencyStampMaxLength)
                .HasColumnName(nameof(IHasConcurrencyStamp.ConcurrencyStamp));
        }
    }

    /// <summary>Configures the concurrency stamp for a strongly-typed entity builder.</summary>
    public static void ConfigureConcurrencyStamp<T>(this EntityTypeBuilder<T> b)
        where T : class, IHasConcurrencyStamp
    {
        b.TryConfigureConcurrencyStamp();
    }

    #endregion

    #region Configure IHasExtraProperties

    /// <summary>
    /// Configures the <c>ExtraProperties</c> column with JSON serialization if the entity implements
    /// <c>IHasExtraProperties</c>. No-ops silently otherwise.
    /// </summary>
    public static void TryConfigureExtraProperties(this EntityTypeBuilder b)
    {
        if (b.Metadata.ClrType.IsAssignableTo<IHasExtraProperties>())
        {
            b.Property<ExtraProperties>(nameof(IHasExtraProperties.ExtraProperties))
                .HasColumnName(nameof(IHasExtraProperties.ExtraProperties))
                .HasConversion(new ExtraPropertiesValueConverter())
                .Metadata.SetValueComparer(new ExtraPropertiesValueComparer());
        }
    }

    /// <summary>Configures <c>ExtraProperties</c> for a strongly-typed entity builder.</summary>
    public static void ConfigureExtraProperties<T>(this EntityTypeBuilder<T> b)
        where T : class, IHasExtraProperties
    {
        b.TryConfigureExtraProperties();
    }

    #endregion
}
