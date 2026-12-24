// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Primitives;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Headless.EntityFramework;

[PublicAPI]
public static class PhoneNumberConfiguration
{
    extension<TEntity>(EntityTypeBuilder<TEntity> builder)
        where TEntity : class
    {
        /// <summary>
        /// Maps a <see cref="PhoneNumber"/> property as an EF Core complex property with a country code and a number
        /// column.
        /// </summary>
        /// <param name="propertyExpression">The property to map.</param>
        /// <param name="isRequired">
        /// <see langword="null"/> follows the property's C# nullability. <see langword="false"/> makes both columns
        /// nullable, and a row that holds no value reads back as <see langword="null"/>. <see langword="true"/> makes
        /// both columns not nullable.
        /// </param>
        /// <param name="codeColumnName">The country code column's name.</param>
        /// <param name="phoneColumnName">The number column's name.</param>
        public void HasComplexPhoneNumber(
            Expression<Func<TEntity, PhoneNumber?>> propertyExpression,
            bool? isRequired = null,
            string codeColumnName = "PhoneCountryCode",
            string phoneColumnName = "PhoneNumber"
        )
        {
            builder.ComplexProperty(propertyExpression, b =>
            {
                b.Property(x => x.CountryCode)
                    .IsRequired()
                    .HasColumnName(codeColumnName)
                    .HasMaxLength(PhoneNumberConstants.Codes.MaxLength);

                b.Property(x => x.Number)
                    .IsRequired()
                    .HasColumnName(phoneColumnName)
                    .HasMaxLength(PhoneNumberConstants.Numbers.MaxLength);

                if (isRequired.HasValue)
                {
                    b.IsRequired(isRequired.Value);
                }
            });
        }

        /// <summary>
        /// Maps a <see cref="PhoneNumber"/> property as an EF Core complex property with a country code and a number
        /// column.
        /// </summary>
        /// <param name="propertyName">The name of the property to map.</param>
        /// <param name="isRequired">
        /// <see langword="null"/> follows the property's C# nullability. <see langword="false"/> makes both columns
        /// nullable, and a row that holds no value reads back as <see langword="null"/>. <see langword="true"/> makes
        /// both columns not nullable.
        /// </param>
        /// <param name="codeColumnName">The country code column's name.</param>
        /// <param name="phoneColumnName">The number column's name.</param>
        public void HasComplexPhoneNumber(
            string propertyName,
            bool? isRequired = null,
            string codeColumnName = "PhoneCountryCode",
            string phoneColumnName = "PhoneNumber"
        )
        {
            builder.ComplexProperty(propertyName, b =>
            {
                b.Property(nameof(PhoneNumber.CountryCode))
                    .IsRequired()
                    .HasColumnName(codeColumnName)
                    .HasMaxLength(PhoneNumberConstants.Codes.MaxLength);

                b.Property(nameof(PhoneNumber.Number))
                    .IsRequired()
                    .HasColumnName(phoneColumnName)
                    .HasMaxLength(PhoneNumberConstants.Numbers.MaxLength);

                if (isRequired.HasValue)
                {
                    b.IsRequired(isRequired.Value);
                }
            });
        }

        public void OwnsPhoneNumber(
            Expression<Func<TEntity, PhoneNumber?>> propertyExpression,
            bool isRequired = true,
            string codeColumnName = "PhoneCountryCode",
            string phoneColumnName = "PhoneNumber"
        )
        {
            builder.OwnsOne(propertyExpression, b =>
            {
                b.Property(x => x.CountryCode)
                    .IsRequired(isRequired)
                    .HasColumnName(codeColumnName)
                    .HasMaxLength(PhoneNumberConstants.Codes.MaxLength);

                b.Property(x => x.Number)
                    .IsRequired(isRequired)
                    .HasColumnName(phoneColumnName)
                    .HasMaxLength(PhoneNumberConstants.Numbers.MaxLength);
            });
        }
    }

    public static void OwnsPhoneNumber(
        this EntityTypeBuilder builder,
        Type entityType,
        string propertyName,
        bool isRequired = true,
        string codeColumnName = "PhoneCountryCode",
        string phoneColumnName = "PhoneNumber"
    )
    {
        builder.OwnsOne(entityType, propertyName, b =>
        {
            b.Property(nameof(PhoneNumber.CountryCode))
                .IsRequired(isRequired)
                .HasColumnName(codeColumnName)
                .HasMaxLength(PhoneNumberConstants.Codes.MaxLength);

            b.Property(nameof(PhoneNumber.Number))
                .IsRequired(isRequired)
                .HasColumnName(phoneColumnName)
                .HasMaxLength(PhoneNumberConstants.Numbers.MaxLength);
        });
    }
}
